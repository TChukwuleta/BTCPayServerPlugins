using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Client.Models;
using BTCPayServer.Controllers;
using BTCPayServer.Data;
using BTCPayServer.Models;
using BTCPayServer.Plugins.SatoshiTickets.Data;
using BTCPayServer.Plugins.SatoshiTickets.Helper;
using BTCPayServer.Plugins.SatoshiTickets.Helper.Extensions;
using BTCPayServer.Plugins.SatoshiTickets.Services;
using BTCPayServer.Plugins.SatoshiTickets.ViewModels;
using BTCPayServer.Services;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using NBitcoin;
using NBitcoin.DataEncoders;
using Newtonsoft.Json.Linq;
using NicolasDorier.RateLimits;
using QRCoder;
using TransactionStatus = BTCPayServer.Plugins.SatoshiTickets.Data.TransactionStatus;

namespace BTCPayServer.Plugins.SatoshiTickets;

[AllowAnonymous]
[Route("~/plugins/{storeId}/satoshi-tickets/public/", Order = 1)]
[Route("~/plugins/{storeId}/ticket/public/", Order = 2)]
public class UITicketSalesPublicController(UriResolver uriResolver,
        IFileService fileService,
        StoreRepository storeRepo,
        EmailService emailService,
        TicketService ticketService,
        UIInvoiceController invoiceController,
        DiscountCodeService discountCodeService,
        SimpleTicketSalesDbContextFactory dbContextFactory) : Controller
{
    private const string SessionKeyOrder = "Ticket_Order_";
    private const string SessionKeyReferral = "Ticket_Referral_";

    private void CaptureReferralCode(string eventId, string referralCode)
    {
        if (string.IsNullOrWhiteSpace(referralCode)) return;
        var key = $"{SessionKeyReferral}{eventId}";
        HttpContext.Session.SetString(key, DiscountCodeService.Normalize(referralCode));
    }

    [HttpGet("event/{eventId}/summary")]
    public async Task<IActionResult> EventSummary(string storeId, string eventId, string @ref = null)
    {
        var storeData = await storeRepo.FindStore(storeId);
        if (storeData == null) return NotFound();

        CaptureReferralCode(eventId, @ref);
        await using var ctx = dbContextFactory.CreateContext();
        var ticketEvent = ctx.Events.FirstOrDefault(c => c.StoreId == storeId && c.Id == eventId);
        if (!ValidateEvent(ctx, storeId, eventId))
            return NotFound();

        var getFile = ticketEvent.EventLogo == null ? null : await fileService.GetFileUrl(Request.GetAbsoluteRootUri(), ticketEvent.EventLogo);
        var imageUrl = getFile == null ? null : await uriResolver.Resolve(Request.GetAbsoluteRootUri(), new UnresolvedUri.Raw(getFile));
        return View(new EventSummaryViewModel
        {
            StoreId = storeId,
            StoreName = storeData.StoreName,
            StoreBranding = await StoreBrandingViewModel.CreateAsync(Request, uriResolver, storeData.GetStoreBlob()),
            EventTitle = ticketEvent.Title,
            EventDate = ticketEvent.StartDate,
            EndDate = ticketEvent.EndDate,
            EventId = ticketEvent.Id,
            EventImageUrl = imageUrl,
            Description = ticketEvent.Description,
            EventType = ticketEvent.EventType,
        });
    }


    [HttpGet("event/{eventId}/summary/tickets")]
    public async Task<IActionResult> EventTicket(string storeId, string eventId, string @ref = null)
    {
        var storeData = await storeRepo.FindStore(storeId);
        if (storeData == null) return NotFound();

        CaptureReferralCode(eventId, @ref);
        await using var ctx = dbContextFactory.CreateContext();
        var ticketEvent = ctx.Events.FirstOrDefault(c => c.StoreId == storeId && c.Id == eventId);
        if (!ValidateEvent(ctx, storeId, eventId))
            return NotFound();

        var ticketTypes = ctx.TicketTypes.Where(t => t.EventId == eventId && t.TicketTypeState == DiscountCodeState.Active)
                            .Select(t => new TicketTypeViewModel
                            {
                                StoreId = storeId,
                                Name = t.Name,
                                Price = t.Price,
                                Description = t.Description,
                                QuantityAvailable = t.Quantity - t.QuantitySold,
                                TicketTypeId = t.Id,
                                EventId = t.EventId
                            }).ToList();

        var pending = PendingPerType(ctx, storeId, eventId, null, HoldWindow(storeData));
        foreach (var t in ticketTypes)
            t.QuantityAvailable -= pending.GetValueOrDefault(t.TicketTypeId);

        return View(new EventTicketPageViewModel
        {
            StoreId = storeId,
            StoreName = storeData.StoreName,
            StoreBranding = await StoreBrandingViewModel.CreateAsync(Request, uriResolver, storeData.GetStoreBlob()),
            EventTitle = ticketEvent.Title,
            Currency = ticketEvent.Currency,
            EventDate = ticketEvent.StartDate,
            EventId = ticketEvent.Id,
            Description = ticketEvent.Description,
            Location = ticketEvent.Location,
            EventType = ticketEvent.EventType,
            TicketTypes = ticketTypes
        });
    }


    [HttpPost("save-event-tickets")]
    public async Task<IActionResult> SaveEventTickets(string storeId, string eventId, EventTicketPageViewModel model)
    {
        if (model.Tickets?.Any(t => t.Quantity > 0) != true)
            return RedirectToAction(nameof(EventTicket), new { storeId, eventId });

        await using var ctx = dbContextFactory.CreateContext();
        var ticketEvent = ctx.Events.FirstOrDefault(c => c.StoreId == storeId && c.Id == eventId);
        if (!ValidateEvent(ctx, storeId, eventId))
            return NotFound();

        var storeData = await storeRepo.FindStore(storeId);
        if (storeData == null) return NotFound();

        var ticketTypes = ctx.TicketTypes.Where(c => c.EventId == eventId).ToDictionary(t => t.Id);
        var requested = RequestedPerType(model.Tickets, ticketTypes);
        if (requested is null)
            return RedirectToAction(nameof(EventTicket), new { storeId, eventId });
        var soldOut = FirstSoldOut(requested, ticketTypes, PendingPerType(ctx, storeId, eventId, null, HoldWindow(storeData)));
        if (soldOut is not null)
        {
            TempData[WellKnownTempData.ErrorMessage] = $"Not enough tickets left for {soldOut}. Someone may be finishing a purchase, try again in a few minutes.";
            return RedirectToAction(nameof(EventTicket), new { storeId, eventId });
        }

        string txnId = Encoders.Base58.EncodeData(RandomUtils.GetBytes(10));
        var sessionKey = $"{SessionKeyOrder}{eventId}_{txnId}";
        var newOrder = new TicketOrderViewModel
        {
            TxnId = txnId,
            EventId = eventId,
            StoreId = storeId,
            IsStepOneComplete = true,
            Tickets = model.Tickets.Where(t => t.Quantity > 0).ToList()
        };
        var referralKey = $"{SessionKeyReferral}{eventId}";
        var referralCode = HttpContext.Session.GetString(referralKey);
        if (!string.IsNullOrEmpty(referralCode))
        {
            var application = await discountCodeService.Evaluate(storeId, eventId, referralCode, BuildCartFromDb(model.Tickets, ticketTypes));
            if (application.IsValid)
                newOrder.DiscountCode = referralCode;
            HttpContext.Session.Remove(referralKey);
        }
        HttpContext.Session.SetObject(sessionKey, newOrder);
        return RedirectToAction(nameof(EventContactDetails), new { storeId, eventId, txnId });
    }


    [HttpGet("event/{eventId}/summary/contact")]
    public async Task<IActionResult> EventContactDetails(string storeId, string eventId, string txnId)
    {
        var sessionKey = $"{SessionKeyOrder}{eventId}_{txnId}";
        var order = HttpContext.Session.GetObject<TicketOrderViewModel>(sessionKey);
        if (order?.Tickets?.Any() != true)
            return RedirectToAction(nameof(EventTicket), new { storeId, eventId });

        var storeData = await storeRepo.FindStore(storeId);
        if (storeData == null) return NotFound();

        await using var ctx = dbContextFactory.CreateContext();
        var ticketEvent = ctx.Events.FirstOrDefault(c => c.StoreId == storeId && c.Id == eventId);
        if (!ValidateEvent(ctx, storeId, eventId))
            return NotFound();

        var contactInfo = new List<TicketContactInfoViewModel>();
        var saved = order.ContactInfo ?? new List<TicketContactInfoViewModel>();
        var flatIndex = 0;
        foreach (var ticket in order.Tickets)
        {
            for (int i = 0; i < ticket.Quantity; i++)
            {
                var prior = flatIndex < saved.Count ? saved[flatIndex] : null;
                contactInfo.Add(new TicketContactInfoViewModel
                {
                    TicketTypeId = ticket.TicketTypeId,
                    TicketTypeName = ticket.TicketTypeName,
                    Quantity = 1,
                    FirstName = prior?.FirstName,
                    LastName = prior?.LastName,
                    Email = prior?.Email
                });
                flatIndex++;
            }
        }

        var vm = new ContactInfoPageViewModel
        {
            TxnId = txnId,
            EventId = eventId,
            StoreId = storeId,
            StoreName = storeData.StoreName,
            Currency = ticketEvent.Currency,
            Tickets = order.Tickets,
            EventTitle = ticketEvent.Title,
            StoreBranding = await StoreBrandingViewModel.CreateAsync(Request, uriResolver, storeData.GetStoreBlob()),
            ContactInfo = contactInfo,
            DiscountCode = order.DiscountCode
        };

        if (!string.IsNullOrEmpty(order.DiscountCode))
        {
            var application = await discountCodeService.Evaluate(storeId, eventId, order.DiscountCode, BuildCart(order.Tickets));
            if (application.IsValid)
            {
                vm.DiscountApplied = true;
                vm.DiscountAmount = application.DiscountAmount;
            }
            else
            {
                order.DiscountCode = null;
                HttpContext.Session.SetObject(sessionKey, order);
                vm.DiscountMessage = application.ErrorMessage;
            }
        }
        if (!string.IsNullOrEmpty(order.DiscountMessage))
        {
            vm.DiscountMessage = order.DiscountMessage;
            order.DiscountMessage = null;
            HttpContext.Session.SetObject(sessionKey, order);
        }
        return View(vm);
    }


    [HttpPost("save-contact-details")]
    public async Task<IActionResult> SaveContactDetails(string storeId, string eventId, ContactInfoPageViewModel model)
    {
        if (model == null)
            return NotFound();

        if (model?.ContactInfo is null or { Count: 0 })
            return RedirectToAction(nameof(EventContactDetails), new { storeId, eventId, txnId = model.TxnId });

        var storeData = await storeRepo.FindStore(storeId);
        if (storeData == null) return NotFound();

        var sessionKey = $"{SessionKeyOrder}{eventId}_{model.TxnId}";
        var orderViewModel = HttpContext.Session.GetObject<TicketOrderViewModel>(sessionKey);
        if (orderViewModel?.Tickets is null or { Count: 0 })
            return RedirectToAction(nameof(EventTicket), new { storeId, eventId });

        await using var ctx = dbContextFactory.CreateContext();
        var ticketEvent = ctx.Events.FirstOrDefault(c => c.StoreId == storeId && c.Id == eventId);
        var ticketTypes = ctx.TicketTypes.Where(c => c.EventId == eventId).ToDictionary(t => t.Id);
        if (!ValidateEvent(ctx, storeId, eventId))
            return NotFound();

        var order = ctx.Orders.FirstOrDefault(o => o.StoreId == storeId && o.EventId == eventId && o.TxnId == model.TxnId);
        if (!string.IsNullOrEmpty(order?.InvoiceId))
            return RedirectToAction(nameof(UIInvoiceController.Checkout), "UIInvoice", new { invoiceId = order.InvoiceId });

        var requested = RequestedPerType(orderViewModel.Tickets, ticketTypes);
        var soldOut = requested is null ? "the selected tickets" : FirstSoldOut(requested, ticketTypes, PendingPerType(ctx, storeId, eventId, model.TxnId, HoldWindow(storeData)));
        if (soldOut is not null)
        {
            TempData[WellKnownTempData.ErrorMessage] = $"Not enough tickets left for {soldOut}";
            return RedirectToAction(nameof(EventTicket), new { storeId, eventId });
        }
        orderViewModel.ContactInfo = model.ContactInfo;
        orderViewModel.IsStepTwoComplete = true; // Move to Payment step
        HttpContext.Session.SetObject(sessionKey, orderViewModel);
        var deliveryOption = Request.Form["ticketDeliveryOption"].ToString();
        var sendIndividually = deliveryOption == "individual";
        var expectedTickets = orderViewModel.Tickets.Sum(t => t.Quantity);
        if (model.ContactInfo.Count != expectedTickets)
        {
            TempData[WellKnownTempData.ErrorMessage] = "Contact information does not match the number of tickets selected";
            return RedirectToAction(nameof(EventContactDetails), new { storeId, eventId, txnId = model.TxnId });
        }
        var now = DateTimeOffset.UtcNow;
        var tickets = new List<Ticket>();
        if (order == null)
        {
            order = new Order
            {
                TxnId = model.TxnId,
                EventId = eventId,
                StoreId = storeId,
                Currency = ticketEvent.Currency,
                PaymentStatus = TransactionStatus.New.ToString(),
                CreatedAt = now,
                TotalAmount = 0,
            };
            ctx.Orders.Add(order);
            await ctx.SaveChangesAsync();
        }
        var contactIndex = 0;
        foreach (var ticketRequest in orderViewModel.Tickets)
        {
            var ticketType = ticketTypes[ticketRequest.TicketTypeId];
            for (int i = 0; i < ticketRequest.Quantity; i++)
            {
                var contact = sendIndividually ? model.ContactInfo[contactIndex] : model.ContactInfo[0];
                string ticketTxn = Encoders.Base58.EncodeData(RandomUtils.GetBytes(10));
                var ticket = new Ticket
                {
                    StoreId = storeId,
                    EventId = eventId,
                    TicketTypeId = ticketType.Id,
                    Amount = ticketType.Price,
                    QRCodeLink = Url.Action(nameof(EventTicketDisplay), "UITicketSalesPublic", new { storeId, eventId, orderId = order.Id, txnNumber = ticketTxn }, Request.Scheme),
                    FirstName = contact.FirstName?.Trim() ?? string.Empty,
                    LastName = contact.LastName?.Trim() ?? string.Empty,
                    Email = contact.Email?.Trim() ?? string.Empty,
                    CreatedAt = now,
                    TxnNumber = ticketTxn,
                    TicketNumber = $"EVT-{eventId:D4}-{now:yyMMdd}-{ticketTxn}",
                    TicketTypeName = ticketType.Name,
                    PaymentStatus = TransactionStatus.New.ToString()
                };
                tickets.Add(ticket);
                contactIndex++;
            }
        }
        order.Tickets = tickets;
        var subtotal = tickets.Sum(t => t.Amount);
        order.SubtotalAmount = subtotal;
        order.TotalAmount = subtotal;
        if(!string.IsNullOrEmpty(orderViewModel.DiscountCode))
        {
            var application = await discountCodeService.Evaluate(storeId, eventId, orderViewModel.DiscountCode, BuildCartFromDb(orderViewModel.Tickets, ticketTypes));
            if (application.IsValid && application.DiscountAmount > 0)
            {
                order.DiscountCodeId = application.Code.Id;
                order.DiscountCodeValue = application.Code.Code;
                order.DiscountAmount = application.DiscountAmount;
                order.TotalAmount = subtotal - application.DiscountAmount;

                var code = application.Code;
                foreach (var t in tickets)
                {
                    bool eligible = code.TicketTypeId == null || t.TicketTypeId == code.TicketTypeId;
                    t.DiscountAmount = eligible ? Math.Round(t.Amount * (code.Value / 100m), 2, MidpointRounding.AwayFromZero) : 0m;
                }
            }
            else
            {
                orderViewModel.DiscountCode = null;
                HttpContext.Session.SetObject(sessionKey, orderViewModel);
            }
        }
        InvoiceEntity invoice;
        try
        {
            invoice = await CreateInvoice(storeData, order, ticketEvent.Currency, Request.GetAbsoluteRoot(), ticketEvent.RedirectUrl ?? string.Empty);
        }
        catch (BitpayHttpException ex)
        {
            TempData.SetStatusMessageModel(new StatusMessageModel
            {
                Html = ex.Message.Replace("\n", "<br />", StringComparison.OrdinalIgnoreCase),
                Severity = StatusMessageModel.StatusSeverity.Error,
                AllowDismiss = true
            });
            return RedirectToAction(nameof(EventContactDetails), new { storeId, eventId, txnId = model.TxnId });
        }
        order.InvoiceId = invoice.Id;
        order.InvoiceStatus = invoice.Status.ToString();
        ctx.Orders.Update(order);
        await ctx.SaveChangesAsync();
        return RedirectToAction(nameof(UIInvoiceController.Checkout), "UIInvoice", new { invoiceId = invoice.Id });
    }


    [HttpGet("event/{eventId}/ticket/{orderId}/summary")]
    public async Task<IActionResult> EventTicketDisplay(string storeId, string eventId, string orderId, string txnNumber)
    {
        var store = await storeRepo.FindStore(storeId);
        if (store == null) return NotFound();

        await using var ctx = dbContextFactory.CreateContext();

        var order = ctx.Orders.AsNoTracking().Include(c => c.Tickets).FirstOrDefault(o => o.StoreId == storeId && o.EventId == eventId && o.Id == orderId);
        if (order?.Tickets?.Any() != true) return NotFound();

        var tickets = order.Tickets.AsEnumerable();
        if (!string.IsNullOrEmpty(txnNumber))
        {
            var anchorTicket = order.Tickets.FirstOrDefault(c => c.TxnNumber == txnNumber);
            if (anchorTicket == null) return NotFound();
            tickets = order.Tickets.Where(c => string.Equals(c.Email, anchorTicket.Email, StringComparison.OrdinalIgnoreCase));
        }
        var ticketEvent = ctx.Events.FirstOrDefault(c => c.StoreId == storeId && c.Id == eventId);
        if (ticketEvent == null || !tickets.Any()) return NotFound();

        return View(new TicketViewModel
        {
            EventName = ticketEvent.Title,
            Location = ticketEvent.Location,
            StartDate = ticketEvent.StartDate,
            EndDate = ticketEvent.EndDate,
            PurchaseDate = order.PurchaseDate ?? order.CreatedAt,
            Tickets = tickets.Select(t => new TicketListViewModel
            {
                FirstName = t.FirstName,
                LastName = t.LastName,
                Email = t.Email,
                Currency = order.Currency,
                Amount = t.Amount,
                TicketNumber = t.TicketNumber,
                TxnNumber = t.TxnNumber,
                TicketType = t.TicketTypeName,
                QrCodeUrl = GenerateQrCodeDataUrl(t.TicketNumber),
            }).ToList(),
            StoreBranding = await StoreBrandingViewModel.CreateAsync(Request, uriResolver, store.GetStoreBlob()),
        });
    }

    [HttpPost("event/{eventId}/summary/contact/apply-discount")]
    public async Task<IActionResult> ApplyDiscount(string storeId, string eventId, ContactInfoPageViewModel model)
    {
        var sessionKey = $"{SessionKeyOrder}{eventId}_{model.TxnId}";
        var order = HttpContext.Session.GetObject<TicketOrderViewModel>(sessionKey);
        if (order?.Tickets?.Any() != true)
            return RedirectToAction(nameof(EventTicket), new { storeId, eventId });

        if (model.ContactInfo is { Count: > 0 })
            order.ContactInfo = model.ContactInfo;

        var normalized = DiscountCodeService.Normalize(model.DiscountCode);
        if (string.IsNullOrEmpty(normalized))
        {
            var wasApplied = !string.IsNullOrEmpty(order.DiscountCode);
            order.DiscountCode = null;
            order.DiscountMessage = wasApplied ? null : "Enter a discount code";
            HttpContext.Session.SetObject(sessionKey, order);
            return RedirectToAction(nameof(EventContactDetails), new { storeId, eventId, txnId = model.TxnId });
        }

        var application = await discountCodeService.Evaluate(storeId, eventId, normalized, BuildCart(order.Tickets));
        if (application.IsValid)
        {
            order.DiscountCode = normalized;
            order.DiscountMessage = null;
        }
        else
        {
            order.DiscountCode = null;
            order.DiscountMessage = application.ErrorMessage;
        }
        HttpContext.Session.SetObject(sessionKey, order);
        return RedirectToAction(nameof(EventContactDetails), new { storeId, eventId, txnId = model.TxnId });
    }

    private static IReadOnlyList<DiscountCartLine> BuildCart(IEnumerable<TicketSelectionViewModel> tickets)
    {
        return tickets.Select(t => new DiscountCartLine(t.TicketTypeId, t.Price, t.Quantity)).ToList();
    }

    private static Dictionary<string, int> RequestedPerType(IEnumerable<TicketSelectionViewModel> lines, Dictionary<string, TicketType> ticketTypes)
    {
        var requested = new Dictionary<string, int>();
        foreach (var line in lines ?? Enumerable.Empty<TicketSelectionViewModel>())
        {
            if (line.Quantity == 0) continue;
            if (line.Quantity < 0 || line.TicketTypeId is null || !ticketTypes.ContainsKey(line.TicketTypeId)) return null;
            requested[line.TicketTypeId] = requested.GetValueOrDefault(line.TicketTypeId) + line.Quantity;
        }
        return requested.Count == 0 ? null : requested;
    }

    private static Dictionary<string, int> PendingPerType(SimpleTicketSalesDbContext ctx, string storeId, string eventId, string excludeTxnId, TimeSpan holdFor)
    {
        var since = DateTimeOffset.UtcNow - holdFor;
        return ctx.Orders.AsNoTracking()
            .Where(o => o.StoreId == storeId && o.EventId == eventId && o.InvoiceId != null
                        && o.PaymentStatus == TransactionStatus.New.ToString() && o.TxnId != excludeTxnId
                        && o.CreatedAt >= since)
            .SelectMany(o => o.Tickets)
            .GroupBy(t => t.TicketTypeId)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionary(x => x.Key, x => x.Count);
    }

    private static TimeSpan HoldWindow(BTCPayServer.Data.StoreData store) => store.GetStoreBlob().InvoiceExpiration + TimeSpan.FromMinutes(1);

    private static string FirstSoldOut(Dictionary<string, int> requested, Dictionary<string, TicketType> ticketTypes, Dictionary<string, int> pending)
    {
        foreach (var (id, qty) in requested)
        {
            var tt = ticketTypes[id];
            if (tt.Quantity - tt.QuantitySold - pending.GetValueOrDefault(id) < qty)
                return tt.Name;
        }
        return null;
    }

    private static IReadOnlyList<DiscountCartLine> BuildCartFromDb(IEnumerable<TicketSelectionViewModel> tickets, Dictionary<string, TicketType> ticketTypes)
    {
        return tickets.Where(t => ticketTypes.ContainsKey(t.TicketTypeId))
            .Select(t => new DiscountCartLine(t.TicketTypeId, ticketTypes[t.TicketTypeId].Price, t.Quantity)).ToList();
    }

    [HttpGet("satoshiticket/jsqr_min.js")]
    public async Task<IActionResult> GetQRScannerJs(string storeId)
    {
        var store = await storeRepo.FindStore(storeId);
        if (store == null) return NotFound();

        return Content(emailService.GetEmbeddedResourceContent("Resources.js.jsqr_min.js"), "text/javascript");
    }

    [HttpGet("{eventId}/check-in/{token}")]
    public async Task<IActionResult> TicketCheckin(string storeId, string eventId, string token)
    {
        await using var ctx = dbContextFactory.CreateContext();
        var ev = ctx.Events.FirstOrDefault(e => e.Id == eventId && e.StoreId == storeId);
        var allSettings = await storeRepo.GetSettingAsync<Dictionary<string, EventCheckInSettings>>(storeId, Plugin.CheckinSettingsName);
        var settings = allSettings?.GetValueOrDefault(eventId);
        if (ev == null || !CheckInTokenHelper.VerifyToken(token, settings))
            return NotFound();

        var pinRequired = settings is { PinEnabled: true, } && HttpContext.Session.GetString($"CheckIn_{eventId}") != "authorized";
        return View(new TicketScannerViewModel
        {
            StoreId = storeId,
            EventId = eventId,
            EventName = ev.Title,
            Token = token,
            PinRequired = pinRequired
        });
    }

    [HttpPost("{eventId}/check-in/{token}/verify-pin")]
    [RateLimitsFilter(ZoneLimits.Login, Scope = RateLimitsScope.RemoteAddress)]
    public async Task<IActionResult> VerifyPin(string storeId, string eventId, string token, string pin)
    {
        await using var ctx = dbContextFactory.CreateContext();
        var ev = ctx.Events.FirstOrDefault(e => e.Id == eventId && e.StoreId == storeId);
        var allSettings = await storeRepo.GetSettingAsync<Dictionary<string, EventCheckInSettings>>(storeId, Plugin.CheckinSettingsName);
        var settings = allSettings?.GetValueOrDefault(eventId);
        if (ev == null || !CheckInTokenHelper.VerifyToken(token, settings))
            return NotFound();

        if (settings == null || !settings.PinEnabled)
            return RedirectToAction(nameof(TicketCheckin), new { storeId, eventId, token });

        const int maxAttempts = 3;
        const int lockoutMinutes = 15;
        var attemptsKey = $"CheckIn_{eventId}_attempts";
        var lockoutKey = $"CheckIn_{eventId}_lockout";

        var lockoutStr = HttpContext.Session.GetString(lockoutKey);
        if (lockoutStr != null && DateTimeOffset.TryParse(lockoutStr, out var lockedUntil) && lockedUntil > DateTimeOffset.UtcNow)
        {
            TempData["CheckInErrorMessage"] = $"Too many incorrect attempts. Try again in {(int)(lockedUntil - DateTimeOffset.UtcNow).TotalMinutes + 1} minutes.";
            return RedirectToAction(nameof(TicketCheckin), new { storeId, eventId, token });
        }

        if (!CheckInTokenHelper.VerifyPin(pin, settings.PinHash))
        {
            var attempts = int.TryParse(HttpContext.Session.GetString(attemptsKey), out var a) ? a + 1 : 1;
            HttpContext.Session.SetString(attemptsKey, attempts.ToString());

            if (attempts >= maxAttempts)
            {
                var lockoutUntil = DateTimeOffset.UtcNow.AddMinutes(lockoutMinutes);
                HttpContext.Session.SetString(lockoutKey, lockoutUntil.ToString("o"));
                HttpContext.Session.Remove(attemptsKey);
                TempData["CheckInErrorMessage"] = $"Too many incorrect attempts. Locked out for {lockoutMinutes} minutes.";
            }
            else
            {
                TempData["CheckInErrorMessage"] = $"Invalid PIN. {maxAttempts - attempts} attempt(s) remaining.";
            }
            return RedirectToAction(nameof(TicketCheckin), new { storeId, eventId, token });
        }
        HttpContext.Session.Remove(attemptsKey);
        HttpContext.Session.Remove(lockoutKey);
        HttpContext.Session.SetString($"CheckIn_{eventId}", "authorized");
        return RedirectToAction(nameof(TicketCheckin), new { storeId, eventId, token });
    }


    [HttpPost("{eventId}/check-in/{token}/ticket")]
    public async Task<IActionResult> Checkin(string storeId, string eventId, string token, string ticketNumber)
    {
        await using var ctx = dbContextFactory.CreateContext();
        var ev = ctx.Events.FirstOrDefault(e => e.Id == eventId && e.StoreId == storeId);
        var allSettings = await storeRepo.GetSettingAsync<Dictionary<string, EventCheckInSettings>>(storeId, Plugin.CheckinSettingsName);
        var settings = allSettings?.GetValueOrDefault(eventId);
        if (ev == null || !CheckInTokenHelper.VerifyToken(token, settings))
            return NotFound();

        if (settings is { PinEnabled: true } && HttpContext.Session.GetString($"CheckIn_{eventId}") != "authorized")
            return NotFound();

        var checkinTicket = await ticketService.CheckinTicket(eventId, ticketNumber, storeId);
        if (checkinTicket.Success)
        {
            TempData["CheckInSuccessMessage"] = $"Ticket for {checkinTicket.Ticket.FirstName} {checkinTicket.Ticket.LastName} of ticket type: {checkinTicket.Ticket.TicketTypeName} checked-in successfully";
        }
        else
        {
            TempData["CheckInErrorMessage"] = checkinTicket.ErrorMessage;
        }
        return RedirectToAction(nameof(TicketCheckin), new { storeId, eventId, token });
    }

    private async Task<InvoiceEntity> CreateInvoice(BTCPayServer.Data.StoreData store, Order order, string currency, string url, string redirectUrl)
    {
        var ticketSalesSearchTerm = $"{SimpleTicketSalesHostedService.TICKET_SALES_PREFIX}{order.TxnId}";
        var invoiceRequest = new CreateInvoiceRequest()
        {
            Amount = order.TotalAmount,
            Currency = currency,
            Metadata = new JObject
            {
                ["orderId"] = order.Id,
                ["TxnId"] = order.TxnId
            },
            AdditionalSearchTerms = new[]
            {
                order.TxnId.ToString(CultureInfo.InvariantCulture),
                order.Id.ToString(CultureInfo.InvariantCulture),
                ticketSalesSearchTerm
            }
        };
        if (!string.IsNullOrEmpty(redirectUrl))
        {
            invoiceRequest.Checkout = new()
            {
                RedirectURL = redirectUrl
            };
        }
        return await invoiceController.CreateInvoiceCoreRaw(invoiceRequest, store, url, new List<string>() { ticketSalesSearchTerm });
    }

    private bool ValidateEvent(SimpleTicketSalesDbContext ctx, string storeId, string eventId)
    {
        var now = DateTime.UtcNow;
        var ticketEvent = ctx.Events.FirstOrDefault(c => c.StoreId == storeId && c.Id == eventId);
        if (ticketEvent == null || ticketEvent.EventState == Data.DiscountCodeState.Disabled || ticketEvent.StartDate.Date < now.Date || (ticketEvent.EndDate.HasValue && ticketEvent.EndDate.Value.Date < now.Date))
            return false;

        if (ticketEvent.HasMaximumCapacity)
        {
            var totalTicketsSold = ctx.Orders.AsNoTracking().Where(c => c.StoreId == storeId && c.EventId == eventId && c.PaymentStatus == TransactionStatus.Settled.ToString())
                .SelectMany(c => c.Tickets).Count();

            if (totalTicketsSold >= ticketEvent.MaximumEventCapacity)
                return false;
        }
        return true;
    }

    private string GenerateQrCodeDataUrl(string content)
    {
        QRCodeGenerator qrGenerator = new QRCodeGenerator();
        QRCodeData qrCodeData = qrGenerator.CreateQrCode(content, QRCodeGenerator.ECCLevel.Q);
        PngByteQRCode qrCode = new PngByteQRCode(qrCodeData);
        byte[] qrCodeAsPngByteArr = qrCode.GetGraphic(20);
        return $"data:image/png;base64,{Convert.ToBase64String(qrCodeAsPngByteArr)}";
    }
}
