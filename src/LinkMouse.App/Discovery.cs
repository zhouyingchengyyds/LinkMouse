using System.Net;
using System.Net.Sockets;
using System.Text;
using LinkMouse.Core;

namespace LinkMouse.App;

public sealed record DiscoveredPeer(string Name, string Address, int Port, string MachineId);

/// <summary>UDP 广播发现：被控端应答自己的名字、端口和机器标识。</summary>
public static class Discovery
{
    public static List<DiscoveredPeer> Scan(TimeSpan timeout)
    {
        var found = new Dictionary<string, DiscoveredPeer>();

        try
        {
            using var udp = new UdpClient(AddressFamily.InterNetwork);
            udp.EnableBroadcast = true;
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
            udp.Client.ReceiveTimeout = 250;

            byte[] request = Encoding.UTF8.GetBytes(Protocol.DiscoveryMagic);
            var endpoint = new IPEndPoint(IPAddress.Broadcast, Protocol.DiscoveryPort);
            udp.Send(request, request.Length, endpoint);
            udp.Send(request, request.Length, endpoint);

            DateTime deadline = DateTime.UtcNow + timeout;

            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    IPEndPoint? remote = null;
                    byte[] data = udp.Receive(ref remote);
                    if (remote == null)
                        continue;

                    string text = Encoding.UTF8.GetString(data);
                    if (!text.StartsWith(Protocol.OfferMagic, StringComparison.Ordinal))
                        continue;

                    string[] parts = text.Split('|');
                    if (parts.Length < 4)
                        continue;

                    string name = parts[1];
                    if (!int.TryParse(parts[2], out int port))
                        port = Protocol.DefaultPort;

                    string id = parts[3];
                    string key = remote.Address + ":" + port;
                    found[key] = new DiscoveredPeer(name, remote.Address.ToString(), port, id);
                }
                catch (SocketException)
                {
                    // 超时，继续等
                }
            }
        }
        catch
        {
            // 广播失败（比如没有网络）
        }

        return found.Values.OrderBy(p => p.Name).ToList();
    }
}

public sealed class DiscoveryResponder : IDisposable
{
    private UdpClient? _udp;
    private Thread? _thread;
    private volatile bool _running;
    private string _name = "PC";
    private int _port;
    private string _machineId = "";

    public bool Start(string name, int port, string machineId, out string error)
    {
        _name = name.Replace('|', ' ');
        _port = port;
        _machineId = machineId;

        try
        {
            var udp = new UdpClient();
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, Protocol.DiscoveryPort));
            _udp = udp;
            _running = true;

            _thread = new Thread(Loop) { IsBackground = true, Name = "LinkMouse.Discovery" };
            _thread.Start();

            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = Loc.T("无法监听发现端口：", "Cannot listen on discovery port: ") + ex.Message;
            return false;
        }
    }

    private void Loop()
    {
        var remote = new IPEndPoint(IPAddress.Any, 0);

        while (_running)
        {
            try
            {
                byte[] data = _udp!.Receive(ref remote);
                string text = Encoding.UTF8.GetString(data);

                if (!text.StartsWith(Protocol.DiscoveryMagic, StringComparison.Ordinal))
                    continue;

                string offer = $"{Protocol.OfferMagic}|{_name}|{_port}|{_machineId}";
                byte[] payload = Encoding.UTF8.GetBytes(offer);
                _udp.Send(payload, payload.Length, remote);
            }
            catch (SocketException)
            {
                if (!_running)
                    break;
            }
            catch
            {
                break;
            }
        }
    }

    public void Stop()
    {
        _running = false;

        try
        {
            _udp?.Close();
        }
        catch
        {
            // ignore
        }

        _udp = null;
        _thread = null;
    }

    public void Dispose() => Stop();
}
