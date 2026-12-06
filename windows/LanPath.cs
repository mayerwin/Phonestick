using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;

namespace Phonestick
{
    /// <summary>
    /// Keeps the link to the phone on the local network. A VPN that routes the home network
    /// (Tailscale with "use subnets", for example) can take over traffic to the phone even when
    /// both are on the same Wi-Fi: it then makes a detour through another machine, slower and
    /// prone to stalls (seen: a move hung at 99 % for minutes). When the system's route to the
    /// phone does not go through the network adapter that has the phone on its subnet, adb
    /// connects through a small relay on 127.0.0.1 whose connection to the phone starts from
    /// that adapter's address, which makes Windows send it straight over that adapter.
    /// </summary>
    internal static class LanPath
    {
        [DllImport("iphlpapi.dll")]
        private static extern int GetBestInterface(uint destAddr, out uint bestIfIndex);

        /// <summary>The local address to start from to reach ip directly, or null when the system's route already does.</summary>
        public static IPAddress DirectSource(IPAddress ip)
        {
            try
            {
                if (ip == null || ip.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ip)) return null;
                var target = ip.GetAddressBytes();
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    IPInterfaceProperties props;
                    try { props = nic.GetIPProperties(); } catch { continue; }
                    foreach (var ua in props.UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask == null) continue;
                        var a = ua.Address.GetAddressBytes();
                        var m = ua.IPv4Mask.GetAddressBytes();
                        if (m.All(b => b == 255)) continue; // a /32 (VPN address): no subnet
                        bool same = true;
                        for (int i = 0; i < 4; i++) if ((a[i] & m[i]) != (target[i] & m[i])) { same = false; break; }
                        if (!same) continue;
                        int index;
                        try { index = props.GetIPv4Properties().Index; } catch { continue; }
                        uint dest = BitConverter.ToUInt32(target, 0);
                        if (GetBestInterface(dest, out var best) == 0 && best == (uint)index) return null; // already direct
                        return ua.Address;
                    }
                }
            }
            catch (Exception ex) { Log.Write("route check failed: " + ex.Message); }
            return null;
        }

        private static readonly Dictionary<string, Relay> Relays = new Dictionary<string, Relay>();

        /// <summary>
        /// What adb should connect to for the phone's "ip:port": itself when the route is direct,
        /// else "127.0.0.1:N", a relay that reaches the phone straight over the local network.
        /// </summary>
        public static string Endpoint(string endpoint)
        {
            var parts = endpoint.Split(':');
            if (parts.Length != 2 || !IPAddress.TryParse(parts[0], out var ip) || !int.TryParse(parts[1], out var port)) return endpoint;
            var src = DirectSource(ip);
            lock (Relays)
            {
                if (src == null) return endpoint;
                if (Relays.TryGetValue(endpoint, out var r) && r.Source.Equals(src)) return "127.0.0.1:" + r.Port;
                if (r != null) { r.Dispose(); Relays.Remove(endpoint); }
                try
                {
                    r = new Relay(new IPEndPoint(ip, port), src);
                    Relays[endpoint] = r;
                    Log.Write("the route to " + ip + " leaves the local network (a VPN?): connecting from " + src + " directly, through 127.0.0.1:" + r.Port);
                    return "127.0.0.1:" + r.Port;
                }
                catch (Exception ex)
                {
                    Log.Write("direct link to " + endpoint + " not possible: " + ex.Message);
                    return endpoint;
                }
            }
        }

        /// <summary>The phone's ip:port behind a relay's "127.0.0.1:N", or null.</summary>
        public static string RealEndpoint(string serial)
        {
            lock (Relays)
                foreach (var kv in Relays)
                    if (serial == "127.0.0.1:" + kv.Value.Port) return kv.Key;
            return null;
        }

        /// <summary>Accepts adb's connections on 127.0.0.1 and joins each to the phone, started from the given local address.</summary>
        private sealed class Relay : IDisposable
        {
            public readonly IPAddress Source;
            public readonly int Port;
            private readonly TcpListener _listener;
            private readonly IPEndPoint _phone;
            private volatile bool _closed;

            public Relay(IPEndPoint phone, IPAddress source)
            {
                _phone = phone;
                Source = source;
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                new Thread(Accept) { IsBackground = true, Name = "lan relay " + phone }.Start();
            }

            private void Accept()
            {
                while (!_closed)
                {
                    TcpClient local;
                    try { local = _listener.AcceptTcpClient(); } catch { if (_closed) return; continue; }
                    // Only adb on this computer uses it: the listener is on 127.0.0.1.
                    new Thread(() => Join(local)) { IsBackground = true, Name = "lan relay link" }.Start();
                }
            }

            private void Join(TcpClient local)
            {
                Socket remote = null;
                try
                {
                    remote = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    remote.Bind(new IPEndPoint(Source, 0)); // the local network's own address: sent over that adapter
                    remote.Connect(_phone);
                    local.NoDelay = true;
                    var a = local.Client;
                    var b = remote;
                    var t = new Thread(() => Pump(b, a)) { IsBackground = true, Name = "lan relay down" };
                    t.Start();
                    Pump(a, b);
                    t.Join();
                }
                catch { }
                finally
                {
                    try { local.Close(); } catch { }
                    try { remote?.Close(); } catch { }
                }
            }

            private static void Pump(Socket from, Socket to)
            {
                var buf = new byte[1 << 16];
                try
                {
                    int n;
                    while ((n = from.Receive(buf)) > 0)
                    {
                        int off = 0;
                        while (off < n) off += to.Send(buf, off, n - off, SocketFlags.None);
                    }
                    to.Shutdown(SocketShutdown.Send);
                }
                catch
                {
                    try { to.Close(); } catch { }
                    try { from.Close(); } catch { }
                }
            }

            public void Dispose()
            {
                _closed = true;
                try { _listener.Stop(); } catch { }
            }
        }
    }
}
