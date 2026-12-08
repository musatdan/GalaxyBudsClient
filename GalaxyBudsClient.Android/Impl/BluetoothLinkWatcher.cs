using System;
using Android.App;
using Android.Bluetooth;
using Android.Content;
using Android.OS;
using GalaxyBudsClient.Platform;
using Serilog;

namespace GalaxyBudsClient.Android.Impl;

/// <summary>
/// Turns Android's Bluetooth link broadcasts into AutoReconnect notifications, so the
/// client reacts to "earbuds taken out of the case" instead of polling the radio.
/// </summary>
public sealed class BluetoothLinkWatcher : BroadcastReceiver
{
    private const int StateConnected = 2;   // BluetoothAdapter.STATE_CONNECTED
    private static BluetoothLinkWatcher? _instance;

    public static void Start()
    {
        if (_instance != null)
            return;

        AutoReconnect.LinkStateQuery = QueryConnected;

        try
        {
            var filter = new IntentFilter();
            filter.AddAction(BluetoothDevice.ActionAclConnected);
            filter.AddAction(BluetoothDevice.ActionAclDisconnected);
            filter.AddAction(BluetoothAdapter.ActionConnectionStateChanged);

            var receiver = new BluetoothLinkWatcher();
            var ctx = Application.Context;

            if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu)
                ctx.RegisterReceiver(receiver, filter, ReceiverFlags.NotExported);
            else
                ctx.RegisterReceiver(receiver, filter);

            _instance = receiver;
            AutoReconnect.SystemEventsAvailable = true;

            Log.Information("BluetoothLinkWatcher: registered ACL/profile broadcasts");
        }
        catch (Exception ex)
        {
            AutoReconnect.SystemEventsAvailable = false;
            Log.Error(ex, "BluetoothLinkWatcher: registration failed, falling back to adapter polling");
        }

        /* The earbuds may already be connected when the app starts */
        AutoReconnect.NotifyLinkState(QueryConnected());
    }

    public override void OnReceive(Context? context, Intent? intent)
    {
        try
        {
            var action = intent?.Action;
            if (action == null)
                return;

            if (action == BluetoothAdapter.ActionConnectionStateChanged)
            {
                var state = intent!.GetIntExtra(BluetoothAdapter.ExtraConnectionState, -1);
                AutoReconnect.NotifyLinkState(state == StateConnected || QueryConnected());
                return;
            }

            #pragma warning disable CS0618
            var device = intent!.GetParcelableExtra(BluetoothDevice.ExtraDevice) as BluetoothDevice;
            #pragma warning restore CS0618

            var mac = device?.Address;
            var target = BluetoothImpl.Instance.Device.Current?.MacAddress;

            if (mac == null || target == null ||
                !string.Equals(mac, target, StringComparison.OrdinalIgnoreCase))
                return;

            if (action == BluetoothDevice.ActionAclConnected)
            {
                Log.Information("BluetoothLinkWatcher: ACL connected for {Mac}", mac);
                AutoReconnect.NotifyLinkState(true);
            }
            else if (action == BluetoothDevice.ActionAclDisconnected)
            {
                Log.Information("BluetoothLinkWatcher: ACL disconnected for {Mac}", mac);
                /* An ACL drop can be a BLE-only link; confirm with the audio profiles */
                AutoReconnect.NotifyLinkState(QueryConnected());
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "BluetoothLinkWatcher: OnReceive failed");
        }
    }

    /// <summary>Local adapter query - binder IPC only, no Bluetooth radio activity.</summary>
    private static bool QueryConnected()
    {
        try
        {
            var adapter = BluetoothAdapter.DefaultAdapter;
            if (adapter == null || !adapter.IsEnabled)
                return false;

            return (int)adapter.GetProfileConnectionState(ProfileType.A2dp) == StateConnected ||
                   (int)adapter.GetProfileConnectionState(ProfileType.Headset) == StateConnected;
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "BluetoothLinkWatcher: profile state query failed");
            return false;
        }
    }
}