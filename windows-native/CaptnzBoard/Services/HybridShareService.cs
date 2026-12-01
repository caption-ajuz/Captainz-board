using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;
using QRCoder;

namespace CaptnzBoard.Services;

public sealed class ShareResult : IDisposable
{
    public string Url { get; init; } = string.Empty;
    public bool IsLocalLan { get; init; }
    public string ProviderName { get; init; } = string.Empty;
    public BitmapImage QrImage { get; init; } = null!;
    private readonly Action? _cleanup;

    public ShareResult(Action? cleanup = null)
    {
        _cleanup = cleanup;
    }

    public void Dispose() => _cleanup?.Invoke();
}

public static class HybridShareService
{
    private static readonly HttpClient UploadClient = new()
    {
        Timeout = TimeSpan.FromSeconds(10)
    };

    public static async Task<ShareResult> SharePdfAsync(string pdfPath, CancellationToken ct = default)
    {
        byte[] pdfBytes = await File.ReadAllBytesAsync(pdfPath, ct);
        string fileName = Path.GetFileName(pdfPath);

        var (cloudUrl, provider) = await TryUploadWithFallbackAsync(pdfBytes, fileName, ct);
        if (!string.IsNullOrWhiteSpace(cloudUrl))
        {
            return new ShareResult
            {
                Url = cloudUrl,
                IsLocalLan = false,
                ProviderName = provider,
                QrImage = GenerateQrBitmap(cloudUrl)
            };
        }

        // Offline / Zero-Internet Classroom Wi-Fi / Hotspot LAN Server Fallback
        var lanServer = StartLocalLanHttpServer(pdfBytes, fileName);
        return new ShareResult(() => lanServer.Stop())
        {
            Url = lanServer.Url,
            IsLocalLan = true,
            ProviderName = "Offline Classroom LAN Server",
            QrImage = GenerateQrBitmap(lanServer.Url)
        };
    }

    private static async Task<(string? url, string provider)> TryUploadWithFallbackAsync(
        byte[] pdfBytes,
        string fileName,
        CancellationToken ct)
    {
        var tmpUrl = await TryTmpFilesAsync(pdfBytes, fileName, ct);
        if (!string.IsNullOrWhiteSpace(tmpUrl)) return (tmpUrl, "tmpfiles.org");

        var fileIoUrl = await TryFileIoAsync(pdfBytes, fileName, ct);
        if (!string.IsNullOrWhiteSpace(fileIoUrl)) return (fileIoUrl, "file.io");

        var oxoUrl = await Try0x0Async(pdfBytes, fileName, ct);
        if (!string.IsNullOrWhiteSpace(oxoUrl)) return (oxoUrl, "0x0.st");

        return (null, string.Empty);
    }

    private static async Task<string?> TryTmpFilesAsync(byte[] pdfBytes, string fileName, CancellationToken ct)
    {
        try
        {
            using var content = new MultipartFormDataContent();
            var fileContent = new ByteArrayContent(pdfBytes);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            content.Add(fileContent, "file", fileName);

            using var resp = await UploadClient.PostAsync("https://tmpfiles.org/api/v1/upload", content, ct);
            if (!resp.IsSuccessStatusCode) return null;

            string json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("data", out var data) &&
                data.TryGetProperty("url", out var urlProp))
            {
                string? raw = urlProp.GetString();
                if (!string.IsNullOrWhiteSpace(raw))
                    return raw.Replace("tmpfiles.org/", "tmpfiles.org/dl/", StringComparison.OrdinalIgnoreCase);
            }
        }
        catch
        {
            // Fallback to next provider
        }
        return null;
    }

    private static async Task<string?> TryFileIoAsync(byte[] pdfBytes, string fileName, CancellationToken ct)
    {
        try
        {
            using var content = new MultipartFormDataContent();
            var fileContent = new ByteArrayContent(pdfBytes);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            content.Add(fileContent, "file", fileName);

            using var resp = await UploadClient.PostAsync("https://file.io", content, ct);
            if (!resp.IsSuccessStatusCode) return null;

            string json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("link", out var linkProp))
            {
                string? link = linkProp.GetString();
                if (!string.IsNullOrWhiteSpace(link)) return link;
            }
        }
        catch
        {
            // Fallback to next provider
        }
        return null;
    }

    private static async Task<string?> Try0x0Async(byte[] pdfBytes, string fileName, CancellationToken ct)
    {
        try
        {
            using var content = new MultipartFormDataContent();
            var fileContent = new ByteArrayContent(pdfBytes);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            content.Add(fileContent, "file", fileName);

            using var req = new HttpRequestMessage(HttpMethod.Post, "https://0x0.st") { Content = content };
            req.Headers.UserAgent.ParseAdd($"CaptnzBoard/{App.CurrentVersion}");

            using var resp = await UploadClient.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;

            string body = (await resp.Content.ReadAsStringAsync(ct)).Trim();
            if (body.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                return body;
        }
        catch
        {
            // Fallback to local LAN server
        }
        return null;
    }

    public static BitmapImage GenerateQrBitmap(string url)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(url, QRCodeGenerator.ECCLevel.M);
        using var qrCode = new PngByteQRCode(data);
        byte[] pngBytes = qrCode.GetGraphic(14);

        var bmp = new BitmapImage();
        using var ms = new MemoryStream(pngBytes);
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private static LocalPdfServer StartLocalLanHttpServer(byte[] pdfBytes, string fileName)
    {
        var server = new LocalPdfServer(pdfBytes, fileName);
        server.Start();
        return server;
    }

    private sealed class LocalPdfServer
    {
        private readonly byte[] _pdfBytes;
        private readonly string _fileName;
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();

        public string Url { get; private set; } = string.Empty;

        public LocalPdfServer(byte[] pdfBytes, string fileName)
        {
            _pdfBytes = pdfBytes;
            _fileName = fileName;
            _listener = new TcpListener(IPAddress.Any, 0);
        }

        public void Start()
        {
            _listener.Start();
            int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            string ip = GetLocalLanIpv4();
            Url = $"http://{ip}:{port}/{Uri.EscapeDataString(_fileName)}";
            _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
        }

        public void Stop()
        {
            try
            {
                _cts.Cancel();
                _listener.Stop();
            }
            catch
            {
                // Ignore shutdown errors
            }
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var client = await _listener.AcceptTcpClientAsync(ct);
                    _ = Task.Run(() => HandleClientAsync(client), ct);
                }
                catch
                {
                    break;
                }
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    using var stream = client.GetStream();
                    byte[] reqBuf = new byte[2048];
                    _ = await stream.ReadAsync(reqBuf);

                    string header =
                        "HTTP/1.1 200 OK\r\n" +
                        "Content-Type: application/pdf\r\n" +
                        $"Content-Disposition: inline; filename=\"{_fileName}\"\r\n" +
                        $"Content-Length: {_pdfBytes.Length}\r\n" +
                        "Connection: close\r\n" +
                        "Access-Control-Allow-Origin: *\r\n\r\n";

                    byte[] headerBytes = Encoding.ASCII.GetBytes(header);
                    await stream.WriteAsync(headerBytes);
                    await stream.WriteAsync(_pdfBytes);
                    await stream.FlushAsync();
                }
                catch
                {
                    // Ignore client disconnect
                }
            }
        }

        private static string GetLocalLanIpv4()
        {
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork &&
                            !IPAddress.IsLoopback(ua.Address))
                        {
                            return ua.Address.ToString();
                        }
                    }
                }
            }
            catch
            {
                // Fallback below
            }

            return "127.0.0.1";
        }
    }
}
