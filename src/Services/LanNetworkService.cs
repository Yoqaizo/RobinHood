using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace RobinHood.Services;

public class LanAdapterInfo
{
    public string AdapterName { get; set; } = string.Empty;
    public string IpAddress { get; set; } = string.Empty;
    public string NetworkKind { get; set; } = "Local LAN";
    public string BadgeColorHex { get; set; } = "#66C0F4";
    public int Priority { get; set; } = 50;
}

public class LanPeerEntry : INotifyPropertyChanged
{
    private string _address = string.Empty;
    private string _kindLabel = "Peer";
    private string _pingText = "...";
    private string _pingColorHex = "#8B929A";

    public string Address
    {
        get => _address;
        set { _address = value; OnPropertyChanged(); }
    }

    public string KindLabel
    {
        get => _kindLabel;
        set { _kindLabel = value; OnPropertyChanged(); }
    }

    public string PingText
    {
        get => _pingText;
        set { _pingText = value; OnPropertyChanged(); }
    }

    public string PingColorHex
    {
        get => _pingColorHex;
        set { _pingColorHex = value; OnPropertyChanged(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public static class LanNetworkService
{
    public static List<LanAdapterInfo> DetectActiveAdapters()
    {
        var results = new List<LanAdapterInfo>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                string name = ni.Name ?? "";
                string desc = ni.Description ?? "";
                string combined = $"{name} {desc}".ToLowerInvariant();

                if (combined.Contains("wsl") || combined.Contains("hyper-v") ||
                    combined.Contains("vmware") || combined.Contains("virtualbox") ||
                    combined.Contains("vethernet"))
                    continue;

                var props = ni.GetIPProperties();
                foreach (var uni in props.UnicastAddresses)
                {
                    if (uni.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    string ip = uni.Address.ToString();
                    if (ip.StartsWith("127.") || ip.StartsWith("169.254.")) continue;

                    var (kind, color, prio) = ClassifyAdapter(combined, ip);
                    results.Add(new LanAdapterInfo
                    {
                        AdapterName = string.IsNullOrWhiteSpace(name) ? desc : name,
                        IpAddress = ip,
                        NetworkKind = kind,
                        BadgeColorHex = color,
                        Priority = prio
                    });
                }
            }
        }
        catch { }

        return results.OrderBy(a => a.Priority).ThenBy(a => a.AdapterName).ToList();
    }

    public static string ClassifyPeerAddress(string raw)
    {
        string s = raw.Trim();
        if (s.StartsWith("26.")) return "Radmin VPN";
        if (s.StartsWith("25.")) return "Hamachi";
        if (s.StartsWith("100.")) return "Tailscale / VPN";
        if (s.StartsWith("192.168.") || s.StartsWith("10.") || s.StartsWith("172.")) return "Local LAN";
        if (IPAddress.TryParse(s, out _)) return "Direct IP";
        return "Hostname";
    }

    public static async Task<(string Text, string ColorHex)> PingPeerAsync(string rawAddress, int timeoutMs = 1400)
    {
        string host = rawAddress.Trim();
        int colonIdx = host.IndexOf(':');
        if (colonIdx > 0)
            host = host[..colonIdx];

        if (string.IsNullOrWhiteSpace(host))
            return ("Invalid", "#E05252");

        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(host, timeoutMs);
            if (reply.Status == IPStatus.Success)
            {
                long ms = Math.Max(1, reply.RoundtripTime);
                string col = ms < 75 ? "#59BF40" : (ms < 150 ? "#E5A93C" : "#E05252");
                return ($"{ms} ms", col);
            }
            return ("Timeout", "#E05252");
        }
        catch
        {
            return ("Offline", "#E05252");
        }
    }

    private static (string Kind, string Color, int Priority) ClassifyAdapter(string lowerNameDesc, string ip)
    {
        if (lowerNameDesc.Contains("radmin") || ip.StartsWith("26."))
            return ("Radmin VPN", "#59BF40", 1);
        if (lowerNameDesc.Contains("zerotier"))
            return ("ZeroTier VPN", "#59BF40", 2);
        if (lowerNameDesc.Contains("hamachi") || ip.StartsWith("25."))
            return ("Hamachi VPN", "#59BF40", 3);
        if (lowerNameDesc.Contains("tailscale") || ip.StartsWith("100."))
            return ("Tailscale VPN", "#59BF40", 4);
        if (lowerNameDesc.Contains("wireguard") || lowerNameDesc.Contains("tap") || lowerNameDesc.Contains("tun"))
            return ("Virtual VPN", "#59BF40", 5);
        if (lowerNameDesc.Contains("wi-fi") || lowerNameDesc.Contains("wireless") || lowerNameDesc.Contains("wlan"))
            return ("Wi-Fi LAN", "#66C0F4", 10);
        return ("Ethernet LAN", "#66C0F4", 9);
    }
}
