using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using LinkMouse.Core;

namespace LinkMouse.App;

public sealed record LocalAddress(string Address, string Adapter, string Kind, bool HasGateway)
{
    public override string ToString() => $"{Address} · {Loc.T(Kind, Kind switch
    {
        "蓝牙" => "Bluetooth",
        "虚拟网卡" => "Virtual adapter",
        "本机" => "This PC",
        "以太网" => "Ethernet",
        "其他" => "Other",
        _ => Kind,
    })}";
}

/// <summary>本机 IPv4 地址，按“更可能是局域网地址”的顺序排好。</summary>
public static class NetworkInfo
{
    public static IReadOnlyList<LocalAddress> GetLocalAddresses()
    {
        var list = new List<LocalAddress>();

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                    continue;

                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;

                var properties = nic.GetIPProperties();

                bool hasGateway = properties.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !g.Address.Equals(IPAddress.Any));

                string kind = Kind(nic.NetworkInterfaceType, nic.Name, nic.Description);

                foreach (var unicast in properties.UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                        continue;

                    if (IPAddress.IsLoopback(unicast.Address))
                        continue;

                    string ip = unicast.Address.ToString();

                    // 169.254.x.x 是没拿到 DHCP 的临时地址，对面基本连不上
                    if (ip.StartsWith("169.254.", StringComparison.Ordinal))
                        continue;

                    list.Add(new LocalAddress(ip, nic.Name, kind, hasGateway));
                }
            }
        }
        catch
        {
            // 网卡枚举失败就退回 loopback
        }

        var ordered = list
            .OrderByDescending(a => a.HasGateway)
            .ThenBy(a => a.Kind is "虚拟网卡" or "蓝牙" ? 2 : a.Kind == "其他" ? 1 : 0)
            .ThenBy(a => a.Address, StringComparer.Ordinal)
            .ToList();

        if (ordered.Count == 0)
            ordered.Add(new LocalAddress("127.0.0.1", "loopback", "本机", false));

        return ordered;
    }

    /// <summary>
    /// 网卡类别。.NET 把 Hyper-V/WSL/VMware 的虚拟网卡也报成 Ethernet，
    /// 只看 NetworkInterfaceType 会把它们标成「以太网」，用户还以为真插着网线。
    /// </summary>
    private static string Kind(NetworkInterfaceType type, string name, string description)
    {
        string text = (name + " " + description).ToLowerInvariant();

        if (text.Contains("蓝牙") || text.Contains("bluetooth"))
            return "蓝牙";

        if (text.Contains("virtual") || text.Contains("hyper-v") || text.Contains("wsl") ||
            text.Contains("vethernet") || text.Contains("vswitch") || text.Contains("vmware") ||
            text.Contains("virtualbox") || text.Contains("docker"))
            return "虚拟网卡";

        return type switch
        {
            NetworkInterfaceType.Wireless80211 => "Wi-Fi",
            NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet => "以太网",
            _ => "其他",
        };
    }

    /// <summary>最可能被对方连上的地址。</summary>
    public static string Primary => GetLocalAddresses()[0].Address;
}
