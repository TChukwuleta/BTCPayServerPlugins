using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.HostedServices;
using BTCPayServer.Lightning;
using BTCPayServer.Logging;
using BTCPayServer.Payments;
using BTCPayServer.Payments.Lightning;
using BTCPayServer.Plugins.ServerAlert.Data;
using BTCPayServer.Services;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;

namespace BTCPayServer.Plugins.ServerAlert.Services;


public class HealthMonitorService(
    EventAggregator eventAggregator,
    IServiceScopeFactory scopeFactory,
    ExplorerClientProvider explorerClientProvider,
    PaymentMethodHandlerDictionary paymentHandlers,
    Logs logs) : EventHostedServiceBase(eventAggregator, logs), IPeriodicTask
{
    public const int MaxLogEntries = 100;
    private const string StateKey = "ServerAlertMonitorState";

    private MonitorState _state;
    private record AlertTarget(EmailScope EmailScope, string CustomEmails, List<string> BellUserIds);

    protected override void SubscribeToEvents()
    {
        Subscribe<StoreCheckEvent>();
        Subscribe<ServerCheckEvent>();
        Subscribe<PaymentConfigCheckEvent>();
        Subscribe<StoreEvent.Created>();
        Subscribe<StoreEvent.Updated>();
        Subscribe<WalletChangedEvent>();
    }

    public async Task Do(CancellationToken cancellationToken)
    {
        await WithScope(async (alertService, storeRepo, settingsRepo, pullPaymentService) =>
        {
            var serverSettings = await settingsRepo.GetSettingAsync<ServerMonitorSettings>() ?? new();
            if (serverSettings.Enabled)
                PushEvent(new ServerCheckEvent());

            var stores = await storeRepo.GetStores();
            // Catch changes the events missed (restarts, direct database edits).
            if (serverSettings.MonitorPaymentConfigChanges)
            {
                foreach (var store in stores)
                    PushEvent(new PaymentConfigCheckEvent { StoreId = store.Id });
            }

            foreach (var store in stores)
            {
                var key = $"StoreMonitor_{store.Id}";
                var storeSettings = await settingsRepo.GetSettingAsync<StoreMonitorSettings>(key) ?? new();
                if (!storeSettings.Enabled) continue;
                PushEvent(new StoreCheckEvent { Store = store, Settings = storeSettings });
            }
        });
    }

    protected override async Task ProcessEvent(object evt, CancellationToken cancellationToken)
    {
        await WithScope(async (alertService, storeRepo, settingsRepo, pullPaymentService) =>
        {
            switch (evt)
            {
                case ServerCheckEvent:
                    // Read fresh settings: the admin may have changed them since the check was queued.
                    var serverSettings = await settingsRepo.GetSettingAsync<ServerMonitorSettings>() ?? new();
                    if (serverSettings.Enabled && serverSettings.MonitorBitcoinNode)
                        await RunServerCheck("server:bitcoin", "Bitcoin Node / NBXplorer", CheckBitcoinNode, serverSettings, alertService, settingsRepo);
                    break;

                case StoreCheckEvent e:
                    await RunStoreChecks(e.Store, e.Settings, settingsRepo, storeRepo, alertService, pullPaymentService);
                    break;

                case StoreEvent.Created created:
                    await CheckPaymentConfigChanges(created.StoreId, storeRepo, settingsRepo, alertService);
                    break;

                case StoreEvent.Updated updated:
                    await CheckPaymentConfigChanges(updated.StoreId, storeRepo, settingsRepo, alertService);
                    break;

                case WalletChangedEvent walletChanged when walletChanged.WalletId?.StoreId is not null:
                    await CheckPaymentConfigChanges(walletChanged.WalletId.StoreId, storeRepo, settingsRepo, alertService);
                    break;

                case PaymentConfigCheckEvent check:
                    await CheckPaymentConfigChanges(check.StoreId, storeRepo, settingsRepo, alertService);
                    break;
            }
        });
        await base.ProcessEvent(evt, cancellationToken);
    }

    private async Task RunServerCheck(string key, string name, Func<Task<(MonitorStatus, string)>> fn, ServerMonitorSettings settings,
        ServerAlertService serverAlertService, SettingsRepository settingsRepository)
    {
        var (status, message) = await fn();

        // Only log when the status changes, so real alerts don't get pushed out by hourly "Healthy" rows.
        var state = await GetState(settingsRepository);
        var statusChanged = !state.LastServerStatus.TryGetValue(key, out var lastStatus) || lastStatus != status;
        if (statusChanged)
        {
            state.LastServerStatus[key] = status;
            await SaveState(settingsRepository);
            await AppendLog(settingsRepository, new MonitorAlertLog
            {
                CheckName = name,
                Message = message,
                Status = status,
                FiredAt = DateTimeOffset.UtcNow
            });
        }

        await HandleResult(
            key: key,
            title: $"[Server Alert] {name} issue detected",
            recoveryTitle: $"[Server Recovered] {name} is back to normal",
            message: message,
            status: status,
            delivery: settings.Delivery,
            target: await GetAdminTarget(),
            serverAlertService: serverAlertService,
            settingsRepository: settingsRepository);
    }

    private async Task<(MonitorStatus, string)> CheckBitcoinNode()
    {
        try
        {
            var client = explorerClientProvider.GetExplorerClient("BTC");
            if (client is null)
                return (MonitorStatus.Critical, "Cannot reach Bitcoin node: explorer client unavailable.");

            var status = await client.GetStatusAsync();
            if (status is null)
                return (MonitorStatus.Critical, "Bitcoin node is not responding.");

            if (!status.IsFullySynched)
                return (MonitorStatus.Warning, $"Bitcoin node is syncing. Chain height: {status.ChainHeight}.");

            return (MonitorStatus.Healthy, "Bitcoin node is online and synced.");
        }
        catch (Exception ex)
        {
            return (MonitorStatus.Critical, $"Bitcoin node check failed: {ex.Message}");
        }
    }

    private async Task RunStoreChecks(BTCPayServer.Data.StoreData store, StoreMonitorSettings settings,
        SettingsRepository settingsRepository, StoreRepository storeRepository, ServerAlertService serverAlertService, PullPaymentHostedService pullPaymentService)
    {
        var target = await GetStoreOwnerTarget(store.Id, storeRepository);

        if (settings.AlertOnUnprocessedPayout)
        {
            var key = $"store:{store.Id}:payout";
            var threshold = DateTimeOffset.UtcNow.AddHours(-settings.UnprocessedPayoutThresholdHours);

            var payouts = await pullPaymentService.GetPayouts(new PullPaymentHostedService.PayoutQuery
            {
                Stores = new[] { store.Id },
                States = new[] { PayoutState.AwaitingPayment },
            });
            var stalePayouts = payouts.Where(p => p.Date < threshold).ToList();
            var isStale = stalePayouts.Any();

            await HandleResult(
                key: key,
                title: $"Store '{store.StoreName}': {stalePayouts.Count} payout(s) awaiting processing",
                recoveryTitle: $"Store '{store.StoreName}': Payouts are up to date",
                message: isStale
                    ? $"{stalePayouts.Count} approved payout(s) have not been sent for more than " +
                      $"{settings.UnprocessedPayoutThresholdHours} hours. Log in to process or cancel them."
                    : string.Empty,
                status: isStale ? MonitorStatus.Warning : MonitorStatus.Healthy,
                delivery: settings.Delivery,
                target: target,
                serverAlertService: serverAlertService,
                settingsRepository: settingsRepository);
        }

        if (settings.AlertOnLightningNodeOffline || settings.AlertOnLowLightningInbound || settings.AlertOnChannelClose)
        {
            try
            {
                var paymentMethodId = PaymentMethodId.Parse("BTC-LN");
                var config = store.GetPaymentMethodConfig<LightningPaymentMethodConfig>(paymentMethodId, paymentHandlers, onlyEnabled: true);
                if (config is null) return;

                // The handler also builds clients for stores using the server's internal node.
                var client = paymentHandlers.GetLightningHandler("BTC").CreateLightningClient(config);
                if (client is null) return;

                // Channels and liquidity of the internal node belong to the server, not to this store.
                var usesInternalNode = string.IsNullOrEmpty(config.ConnectionString) && !string.IsNullOrEmpty(config.InternalNodeRef);

                LightningNodeInformation info = null;
                var offlineKey = $"store:{store.Id}:lightning:offline";
                var inboundKey = $"store:{store.Id}:lightning:inbound";

                try { info = await client.GetInfo(); }
                catch (Exception ex)
                {
                    if (settings.AlertOnLightningNodeOffline)
                    {
                        await HandleResult(
                            key: offlineKey,
                            title: $"Store '{store.StoreName}': Lightning node unreachable",
                            recoveryTitle: $"Store '{store.StoreName}': Lightning node recovered",
                            message: $"Could not connect to Lightning node: {ex.Message}",
                            status: MonitorStatus.Critical,
                            delivery: settings.Delivery,
                            target: target,
                            serverAlertService: serverAlertService,
                            settingsRepository: settingsRepository);
                    }
                    return;
                }

                if (settings.AlertOnLightningNodeOffline)
                {
                    var isOffline = info is null;

                    await HandleResult(
                        key: offlineKey,
                        title: $"Store '{store.StoreName}': Lightning node not responding",
                        recoveryTitle: $"Store '{store.StoreName}': Lightning node recovered",
                        message: isOffline ? "The Lightning node returned no information. It may be starting up or offline." : string.Empty,
                        status: isOffline ? MonitorStatus.Critical : MonitorStatus.Healthy,
                        delivery: settings.Delivery,
                        target: target,
                        serverAlertService: serverAlertService,
                        settingsRepository: settingsRepository);

                    if (isOffline) return;
                }

                if (usesInternalNode) return;

                var channels = await client.ListChannels();
                if (channels is null) return;

                if (settings.AlertOnLowLightningInbound && channels.Length > 0 && info is not null)
                {
                    var totalCapacity = channels.Sum(c => c.Capacity.MilliSatoshi);
                    var totalLocalBalance = channels.Sum(c => c.LocalBalance.MilliSatoshi);
                    var totalInbound = totalCapacity - totalLocalBalance;
                    if (totalCapacity > 0)
                    {
                        var inboundPercent = (int)((totalInbound * 100) / totalCapacity);
                        var isLow = inboundPercent <= settings.LowLightningInboundThresholdPercent;
                        await HandleResult(
                            key: inboundKey,
                            title: $"Store '{store.StoreName}': Low Lightning inbound liquidity",
                            recoveryTitle: $"Store '{store.StoreName}': Lightning inbound liquidity restored",
                            message: isLow
                                ? $"Only {inboundPercent}% inbound capacity remaining. Incoming Lightning payments may start failing. Consider rebalancing or opening new channels."
                                : string.Empty,
                            status: isLow ? MonitorStatus.Warning : MonitorStatus.Healthy,
                            delivery: settings.Delivery,
                            target: target,
                            serverAlertService: serverAlertService,
                            settingsRepository: settingsRepository);
                    }
                }

                if (settings.AlertOnChannelClose)
                {
                    var currentChannelPoints = channels.Select(c => c.ChannelPoint?.ToString()).Where(cp => cp is not null).ToList();
                    var state = await GetState(settingsRepository);
                    var hadPreviousSnapshot = state.ChannelPoints.TryGetValue(store.Id, out var previousChannelPoints);
                    if (hadPreviousSnapshot && previousChannelPoints is { Count: > 0 })
                    {
                        var disappeared = previousChannelPoints.Except(currentChannelPoints).ToList();
                        if (disappeared.Any())
                        {
                            // A closed channel is a one-off event with nothing to "recover", so it is sent directly.
                            var sent = await SendMonitorAlert(
                                title: $"Store '{store.StoreName}': {disappeared.Count} Lightning channel(s) closed",
                                message: $"{disappeared.Count} channel(s) that existed at the last check are no longer present. This may indicate a force close. Review your Lightning node for details.",
                                severity: AnnouncementSeverity.Warning,
                                level: MonitorStatus.Warning,
                                delivery: settings.Delivery,
                                target: target,
                                serverAlertService: serverAlertService,
                                settingsRepository: settingsRepository);

                            if (!sent) return;
                        }
                    }
                    state.ChannelPoints[store.Id] = currentChannelPoints;
                    await SaveState(settingsRepository);
                }
            }
            catch (Exception ex)
            {
                await HandleResult(
                    key: $"store:{store.Id}:lightning",
                    title: $"Store '{store.StoreName}': Lightning check failed",
                    recoveryTitle: $"Store '{store.StoreName}': Lightning check recovered",
                    message: $"An error occurred while checking Lightning: {ex.Message}",
                    status: MonitorStatus.Warning,
                    delivery: settings.Delivery,
                    target: target,
                    serverAlertService: serverAlertService,
                    settingsRepository: settingsRepository);
            }
        }
    }

    private async Task CheckPaymentConfigChanges(string storeId, StoreRepository storeRepository,
        SettingsRepository settingsRepository, ServerAlertService serverAlertService)
    {
        var serverSettings = await settingsRepository.GetSettingAsync<ServerMonitorSettings>() ?? new();
        if (!serverSettings.MonitorPaymentConfigChanges)
            return;

        var store = await storeRepository.FindStore(storeId);
        if (store is null)
            return;

        var current = FingerprintPaymentConfigs(store);
        var key = $"PaymentConfigSnapshot_{store.Id}";
        var previous = await settingsRepository.GetSettingAsync<PaymentConfigSnapshot>(key);

        // First time we see this store: record a baseline, nothing to compare against yet.
        if (previous is null)
        {
            await settingsRepository.UpdateSetting(new PaymentConfigSnapshot { Fingerprints = current }, key);
            return;
        }

        var previousFingerprints = previous.Fingerprints ?? new();
        var changes = new List<string>();
        foreach (var id in current.Keys.Union(previousFingerprints.Keys).OrderBy(k => k))
        {
            var had = previousFingerprints.TryGetValue(id, out var before);
            var has = current.TryGetValue(id, out var after);
            if (had && has && before != after)
                changes.Add($"{DescribePaymentMethod(id)} changed");
            else if (!had && has)
                changes.Add($"{DescribePaymentMethod(id)} added");
            else if (had && !has)
                changes.Add($"{DescribePaymentMethod(id)} removed");
        }
        if (changes.Count == 0)
            return;

        var message =
            $"The payment settings of store '{store.StoreName}' were changed at {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm} UTC:\n" +
            string.Join("\n", changes.Select(c => $"- {c}")) + "\n\n" +
            "If you or another owner of this store did not make this change, payments may now be going to someone else's wallet. " +
            "Disable the affected payment methods, then review the store's users and API keys.";

        // Owners always; admins only when the server opted in.
        var target = await GetStoreOwnerTarget(store.Id, storeRepository);
        if (serverSettings.NotifyAdminsOfPaymentConfigChanges)
        {
            var admins = await GetAdmins();
            target = new AlertTarget(
                EmailScope.CustomEmails,
                string.Join(",", target.CustomEmails.Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Concat(admins.Select(a => a.Email).Where(e => !string.IsNullOrEmpty(e)))
                    .Distinct(StringComparer.OrdinalIgnoreCase)),
                target.BellUserIds.Concat(admins.Select(a => a.Id)).Distinct().ToList());
        }

        var delivered = await SendMonitorAlert(
            title: $"Store '{store.StoreName}': payment settings changed",
            message: message,
            severity: AnnouncementSeverity.Critical,
            level: MonitorStatus.Critical,
            delivery: AlertDelivery.BothBellAndEmail,
            target: target,
            serverAlertService: serverAlertService,
            settingsRepository: settingsRepository);

        // If nobody got it, keep the old fingerprint so the next check tries again.
        if (!delivered)
            return;

        await AppendLog(settingsRepository, new MonitorAlertLog
        {
            CheckName = $"Payment settings: {store.StoreName}",
            Message = string.Join(", ", changes),
            Status = MonitorStatus.Critical,
            FiredAt = DateTimeOffset.UtcNow
        });

        await settingsRepository.UpdateSetting(new PaymentConfigSnapshot { Fingerprints = current }, key);
    }

    // Only the part that decides where money goes is fingerprinted, so unrelated tweaks
    // (labels, confirmation settings) don't trigger alerts.
    private Dictionary<string, string> FingerprintPaymentConfigs(BTCPayServer.Data.StoreData store)
    {
        var result = new Dictionary<string, string>();
        foreach (var (paymentMethodId, raw) in store.GetPaymentMethodConfigs())
        {
            object parsed = null;
            if (paymentHandlers.TryGetValue(paymentMethodId, out var handler))
            {
                try { parsed = handler.ParsePaymentMethodConfig(raw); }
                catch (Exception) { }
            }

            var material = parsed switch
            {
                DerivationSchemeSettings onChain => onChain.AccountDerivation?.ToString(),
                LightningPaymentMethodConfig ln => ln.ConnectionString ?? $"internal:{ln.InternalNodeRef}",
                _ => null
            } ?? raw.ToString(Formatting.None);

            result[paymentMethodId.ToString()] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material)));
        }
        return result;
    }

    private static string DescribePaymentMethod(string paymentMethodId)
    {
        if (paymentMethodId.EndsWith("-CHAIN", StringComparison.OrdinalIgnoreCase))
            return $"{paymentMethodId} (on-chain wallet)";
        if (paymentMethodId.EndsWith("-LN", StringComparison.OrdinalIgnoreCase))
            return $"{paymentMethodId} (Lightning connection)";
        return paymentMethodId;
    }

    // Sends an alert once when a check goes bad (again if it gets worse), and a recovery
    // message once it is healthy. State is saved so a restart doesn't repeat or lose alerts.
    private async Task HandleResult(string key, string title, string recoveryTitle, string message, MonitorStatus status,
        AlertDelivery delivery, AlertTarget target, ServerAlertService serverAlertService, SettingsRepository settingsRepository)
    {
        var state = await GetState(settingsRepository);
        var hadFired = state.FiredAlerts.TryGetValue(key, out var firedLevel);

        if (status != MonitorStatus.Healthy)
        {
            if (hadFired && firedLevel >= status)
                return;

            var sent = await SendMonitorAlert(
                title: title,
                message: message,
                severity: status == MonitorStatus.Critical ? AnnouncementSeverity.Critical : AnnouncementSeverity.Warning,
                level: status,
                delivery: delivery,
                target: target,
                serverAlertService: serverAlertService,
                settingsRepository: settingsRepository);

            if (!sent) return;
            state.FiredAlerts[key] = status;
            await SaveState(settingsRepository);
        }
        else if (hadFired)
        {
            var sent = await SendMonitorAlert(
                title: recoveryTitle,
                message: $"{title} has been resolved.",
                severity: AnnouncementSeverity.Info,
                level: firedLevel,
                delivery: delivery,
                target: target,
                serverAlertService: serverAlertService,
                settingsRepository: settingsRepository);

            if (!sent) return;
            state.FiredAlerts.Remove(key);
            await SaveState(settingsRepository);
        }
    }

    // Warnings are bell only. Critical alerts follow the delivery setting.
    private async Task<bool> SendMonitorAlert(string title, string message, AnnouncementSeverity severity, MonitorStatus level,
        AlertDelivery delivery, AlertTarget target, ServerAlertService serverAlertService, SettingsRepository settingsRepository)
    {
        var sendBell = level != MonitorStatus.Critical || delivery != AlertDelivery.EmailOnly;
        var sendEmail = level == MonitorStatus.Critical && delivery != AlertDelivery.BellOnly;

        // Never fall back to a wider audience: no recipients means no bell or email.
        if (target.BellUserIds.Count == 0)
            sendBell = false;
        if (target.EmailScope == EmailScope.CustomEmails && string.IsNullOrEmpty(target.CustomEmails))
            sendEmail = false;

        if (!sendBell && !sendEmail)
            return true;

        var s = await settingsRepository.GetSettingAsync<ServerSettings>();
        var serverName = string.IsNullOrWhiteSpace(s?.ServerName) ? "BTCPay Server" : s.ServerName;
        var result = await serverAlertService.SendWithoutSaving(new AlertSettings
        {
            Id = Guid.NewGuid().ToString(),
            Title = title,
            Message = message,
            Severity = severity,
            SendBell = sendBell,
            BellUserIds = string.Join(",", target.BellUserIds),
            EmailScope = sendEmail ? target.EmailScope : EmailScope.None,
            CustomEmailAddresses = target.CustomEmails,
            CreatedAt = DateTimeOffset.UtcNow
        }, serverName);
        return result.BellCount + result.EmailCount > 0;
    }

    private async Task<AlertTarget> GetStoreOwnerTarget(string storeId, StoreRepository storeRepository)
    {
        var owners = await storeRepository.GetStoreUsers(storeId, filterRoles: new[] { StoreRoleId.Owner });
        return new AlertTarget(
            EmailScope.CustomEmails,
            string.Join(",", owners.Where(o => !string.IsNullOrEmpty(o.Email)).Select(o => o.Email)),
            owners.Select(o => o.Id).Distinct().ToList());
    }

    private async Task<AlertTarget> GetAdminTarget()
    {
        var admins = await GetAdmins();
        return new AlertTarget(EmailScope.AdminsOnly, null, admins.Select(a => a.Id).ToList());
    }

    private async Task<IList<ApplicationUser>> GetAdmins()
    {
        using var scope = scopeFactory.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        return await userManager.GetUsersInRoleAsync(Roles.ServerAdmin);
    }

    public const string LogKey = "ServerAlertMonitorLog";

    private static async Task AppendLog(SettingsRepository settingsRepository, MonitorAlertLog entry)
    {
        var log = await settingsRepository.GetSettingAsync<MonitorAlertLogStore>(LogKey) ?? new();
        log.Entries ??= new();
        log.Entries.Insert(0, entry);
        if (log.Entries.Count > MaxLogEntries)
            log.Entries = log.Entries.Take(MaxLogEntries).ToList();
        await settingsRepository.UpdateSetting(log, LogKey);
    }


    private async Task<MonitorState> GetState(SettingsRepository settingsRepository)
    {
        if (_state is null)
        {
            _state = await settingsRepository.GetSettingAsync<MonitorState>(StateKey) ?? new();
            _state.FiredAlerts ??= new();
            _state.LastServerStatus ??= new();
            _state.ChannelPoints ??= new();
        }
        return _state;
    }

    private async Task SaveState(SettingsRepository settingsRepository)
    {
        if (_state is not null)
            await settingsRepository.UpdateSetting(_state, StateKey);
    }

    private async Task WithScope(Func<ServerAlertService, StoreRepository, SettingsRepository, PullPaymentHostedService, Task> action)
    {
        using var scope = scopeFactory.CreateScope();
        var alertService = scope.ServiceProvider.GetRequiredService<ServerAlertService>();
        var storeRepo = scope.ServiceProvider.GetRequiredService<StoreRepository>();
        var settingsRepo = scope.ServiceProvider.GetRequiredService<SettingsRepository>();
        var pullPaymentService = scope.ServiceProvider.GetRequiredService<PullPaymentHostedService>();
        await action(alertService, storeRepo, settingsRepo, pullPaymentService);
    }

    public class ServerCheckEvent
    {
    }

    public class PaymentConfigCheckEvent
    {
        public string StoreId { get; set; }
    }

    public class StoreCheckEvent
    {
        public BTCPayServer.Data.StoreData Store { get; set; }
        public StoreMonitorSettings Settings { get; set; }
    }
}