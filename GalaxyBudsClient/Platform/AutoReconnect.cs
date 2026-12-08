using System;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace GalaxyBudsClient.Platform;

/// <summary>
/// Android reconnect service, event driven.
/// The platform layer reports the OS link state (ACL / profile broadcasts); an RFCOMM
/// session is only ever opened while the OS says the earbuds are connected to this phone.
/// Nothing polls the radio when the earbuds are away.
/// </summary>
public static class AutoReconnect
{
    private const int LinkSettleMs = 1500;
    private const int MinCooldownMs = 5000;
    private const int MaxCooldownMs = 300000;   // 5 minutes
    private const int StableSessionMs = 60000;  // a session shorter than this is "unstable"
    private const int PatcherBusyPollMs = 1000;
    private const int FallbackPollMs = 15000;

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static int _cooldownMs = MinCooldownMs;
    private static DateTime _sessionStart = DateTime.MinValue;
    private static volatile bool _linkUp;
    private static CancellationTokenSource _cts = new();

    /// <summary>Set by the platform watcher when broadcast registration succeeded.</summary>
    public static bool SystemEventsAvailable { get; set; }

    /// <summary>Cheap local adapter query, supplied by the platform layer.</summary>
    public static Func<bool>? LinkStateQuery { get; set; }

    public static void Init()
    {
        if (!PlatformUtils.IsAndroid)
            return;

        var bt = BluetoothImpl.Instance;
        bt.Connected += OnConnected;
        bt.Disconnected += OnDisconnected;
        bt.BluetoothError += OnBluetoothError;

        Log.Information("AutoReconnect: initialized (event-driven)");
        _ = FallbackPollAsync();
    }

    /// <summary>Called by the platform layer whenever the OS link state changes.</summary>
    public static void NotifyLinkState(bool up)
    {
        if (_linkUp == up)
            return;

        _linkUp = up;
        Log.Information("AutoReconnect: system reports earbuds link {State}", up ? "UP" : "DOWN");

        if (up)
            Trigger("system link up");
        else
            Cancel();
    }

    private static void OnConnected(object? sender, EventArgs e)
    {
        _sessionStart = DateTime.UtcNow;
        Log.Information("AutoReconnect: session established");
    }

    private static void OnDisconnected(object? sender, string reason)
    {
        /* MultipointPatcher, the user and app shutdown all disconnect deliberately */
        if (reason.StartsWith("User requested", StringComparison.Ordinal))
            return;

        AccountSession();
        Log.Information("AutoReconnect: connection lost ({Reason})", reason);
        Trigger("connection lost");
    }

    private static void OnBluetoothError(object? sender, BluetoothException e)
    {
        AccountSession();
        Log.Information("AutoReconnect: bluetooth error ({Message})", e.Message);
        Trigger("bluetooth error");
    }

    /* A session that died quickly must NOT reset the backoff, otherwise a connect/drop loop
       keeps the radio busy forever. Only a stable session earns a fast retry again. */
    private static void AccountSession()
    {
        if (_sessionStart == DateTime.MinValue)
            return;

        var lived = DateTime.UtcNow - _sessionStart;
        _sessionStart = DateTime.MinValue;

        _cooldownMs = lived.TotalMilliseconds >= StableSessionMs
            ? MinCooldownMs
            : Math.Min(_cooldownMs * 2, MaxCooldownMs);

        Log.Information("AutoReconnect: session lived {Seconds:F0}s, cooldown now {Cooldown}ms",
            lived.TotalSeconds, _cooldownMs);
    }

    private static void Cancel()
    {
        try { _cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private static void Trigger(string why)
    {
        if (!BluetoothImpl.HasValidDevice)
            return;

        if (!_linkUp)
        {
            Log.Information("AutoReconnect: {Why}, but no system link - idle until a broadcast arrives", why);
            return;
        }

        _ = Task.Run(ReconnectAsync);
    }

    private static async Task ReconnectAsync()
    {
        if (!await Gate.WaitAsync(0))
            return;

        if (_cts.IsCancellationRequested)
        {
            _cts.Dispose();
            _cts = new CancellationTokenSource();
        }
        var token = _cts.Token;

        try
        {
            await Task.Delay(LinkSettleMs, token);

            while (!token.IsCancellationRequested && _linkUp && BluetoothImpl.HasValidDevice)
            {
                var bt = BluetoothImpl.Instance;

                if (bt.IsConnected)
                    return;

                /* MultipointPatcher owns the socket while it works in alt mode */
                if (bt.AlternativeModeEnabled || bt.IsConnectedAlternative)
                {
                    await Task.Delay(PatcherBusyPollMs, token);
                    continue;
                }

                Log.Information("AutoReconnect: connecting (cooldown {Cooldown}ms)", _cooldownMs);
                try
                {
                    await bt.ConnectAsync();
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "AutoReconnect: connect attempt threw");
                }

                /* Connected is raised ~150ms after the socket comes up */
                await Task.Delay(500, token);
                if (bt.IsConnected)
                    return;

                _cooldownMs = Math.Min(_cooldownMs * 2, MaxCooldownMs);
                await Task.Delay(_cooldownMs, token);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Error(ex, "AutoReconnect: reconnect loop failed");
        }
        finally
        {
            Gate.Release();
        }
    }

    /* Only runs when broadcast registration failed. Queries the local adapter (a binder call,
       no radio traffic), so it is cheap; RFCOMM is still gated on the result. */
    private static async Task FallbackPollAsync()
    {
        while (true)
        {
            await Task.Delay(FallbackPollMs);

            if (SystemEventsAvailable)
                return;

            try
            {
                if (LinkStateQuery != null)
                    NotifyLinkState(LinkStateQuery());
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "AutoReconnect: fallback link query failed");
            }
        }
    }
}