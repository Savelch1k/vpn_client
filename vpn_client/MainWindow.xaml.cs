using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Microsoft.Win32;

namespace vpn_client
{
    public partial class MainWindow : Window
    {
        private const int LocalHttpProxyPort = 11809;
        private const int LocalPacServerPort = 11810;
        private const int LocalSocksProxyPort = 11808;

        private readonly ObservableCollection<ServerItem> _servers = new();
        private readonly ObservableCollection<string> _exceptions = new();
        private readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromSeconds(15) };

        private Process? _xrayRuntimeProcess;
        private CancellationTokenSource? _pacServerCts;
        private string _currentPacContent = "";
        private bool _isPacConnected;

        [DllImport("wininet.dll", SetLastError = true)]
        private static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);
        private const int INTERNET_OPTION_SETTINGS_CHANGED = 39;
        private const int INTERNET_OPTION_REFRESH = 37;

        public MainWindow()
        {
            InitializeComponent();
            ServerGrid.ItemsSource = _servers;
            ExceptionList.ItemsSource = _exceptions;
            Closing += MainWindow_Closing;
        }

        private void MainWindow_Closing(object? sender, CancelEventArgs e)
        {
            DisconnectAndClearProxy();
        }

        // ==================== ЗАГРУЗКА ПОДПИСКИ ====================

        private async void LoadButton_Click(object sender, RoutedEventArgs e)
        {
            string url = SubscriptionUrlBox.Text.Trim();
            if (string.IsNullOrEmpty(url))
            {
                StatusText.Text = "Введите ссылку на подписку.";
                return;
            }

            LoadButton.IsEnabled = false;
            StatusText.Text = "Загрузка подписки...";

            try
            {
                string raw = await DownloadWithRetryAsync(url);
                string decoded = DecodeSubscription(raw);

                var parsed = ParseVlessLines(decoded);
                _servers.Clear();
                foreach (var s in parsed)
                    _servers.Add(s);

                StatusText.Text = $"Загружено серверов: {_servers.Count}";
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Ошибка загрузки: {ex.Message}";
            }
            finally
            {
                LoadButton.IsEnabled = true;
            }
        }

        private async Task<string> DownloadWithRetryAsync(string url)
        {
            int maxAttempts = 3;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.UserAgent.ParseAdd("v2rayN/7.0");

                    using var response = await _httpClient.SendAsync(request);
                    response.EnsureSuccessStatusCode();
                    return await response.Content.ReadAsStringAsync();
                }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.BadGateway ||
                                                       ex.StatusCode == HttpStatusCode.ServiceUnavailable ||
                                                       ex.StatusCode == HttpStatusCode.GatewayTimeout)
                {
                    if (attempt == maxAttempts)
                        throw new Exception($"Сервер подписки вернул {ex.StatusCode}. Попробуйте позже.");

                    await Task.Delay(TimeSpan.FromSeconds(attempt * 2));
                    StatusText.Text = $"Повторная попытка {attempt + 1}/{maxAttempts}...";
                }
            }
            throw new Exception("Не удалось загрузить подписку.");
        }

        // ==================== TCP PING ====================

        private async void PingButton_Click(object sender, RoutedEventArgs e)
        {
            if (_servers.Count == 0)
            {
                StatusText.Text = "Сначала загрузите подписку.";
                return;
            }

            PingButton.IsEnabled = false;
            StatusText.Text = "Выполняется TCP Ping (до 16 потоков)...";

            using var semaphore = new SemaphoreSlim(16);
            int done = 0;
            int total = _servers.Count;

            var tasks = new List<Task>();
            foreach (var server in _servers)
            {
                server.Status = "Ожидание";
                server.Ping = null;
                tasks.Add(Task.Run(async () =>
                {
                    await semaphore.WaitAsync();
                    try
                    {
                        await Dispatcher.InvokeAsync(() => server.Status = "TCP...");
                        var sw = Stopwatch.StartNew();
                        using var tcp = new TcpClient();
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                        await tcp.ConnectAsync(server.Host, server.Port, cts.Token);
                        sw.Stop();

                        await Dispatcher.InvokeAsync(() =>
                        {
                            server.Ping = (int)sw.ElapsedMilliseconds;
                            server.Status = "TCP OK";
                        });
                    }
                    catch
                    {
                        await Dispatcher.InvokeAsync(() =>
                        {
                            server.Ping = null;
                            server.Status = "Недоступен";
                        });
                    }
                    finally
                    {
                        semaphore.Release();
                        int current = Interlocked.Increment(ref done);
                        await Dispatcher.InvokeAsync(() =>
                            StatusText.Text = $"TCP Ping: {current}/{total}");
                    }
                }));
            }

            await Task.WhenAll(tasks);
            RefreshSort();
            StatusText.Text = "TCP Ping завершён.";
            PingButton.IsEnabled = true;
        }

        // ==================== REAL DELAY ====================

        private async void RealDelayButton_Click(object sender, RoutedEventArgs e)
        {
            if (_servers.Count == 0)
            {
                StatusText.Text = "Сначала загрузите подписку.";
                return;
            }

            SetTestButtonsEnabled(false);
            StatusText.Text = "Запуск Xray для Real Delay...";

            string xrayPath = Path.Combine(AppContext.BaseDirectory, "xray.exe");
            if (!File.Exists(xrayPath))
            {
                StatusText.Text = $"Не найден xray.exe! Положите его в: {AppContext.BaseDirectory}";
                SetTestButtonsEnabled(true);
                return;
            }

            int basePort = 21000;
            string configPath = Path.Combine(Path.GetTempPath(), "xray_batch_test.json");
            string configJson = BuildBatchTestConfig(_servers, basePort);
            await File.WriteAllTextAsync(configPath, configJson);

            using var process = StartXray(xrayPath, configPath);
            await Task.Delay(600);

            if (process.HasExited)
            {
                StatusText.Text = "Xray завершился с ошибкой при старте теста.";
                SetTestButtonsEnabled(true);
                return;
            }

            using var semaphore = new SemaphoreSlim(8);
            int done = 0;
            int total = _servers.Count;

            var tasks = new List<Task>();
            for (int i = 0; i < _servers.Count; i++)
            {
                int index = i;
                var server = _servers[index];
                int localPort = basePort + index;

                tasks.Add(Task.Run(async () =>
                {
                    await semaphore.WaitAsync();
                    try
                    {
                        await Dispatcher.InvokeAsync(() =>
                        {
                            server.RealDelay = null;
                            server.Status = "Real Delay...";
                        });

                        var sw = Stopwatch.StartNew();
                        using var handler = new SocketsHttpHandler
                        {
                            Proxy = new WebProxy($"http://127.0.0.1:{localPort}"),
                            ConnectTimeout = TimeSpan.FromSeconds(5)
                        };
                        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(6) };

                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                        using var resp = await client.GetAsync("http://cp.cloudflare.com/generate_204", cts.Token);
                        sw.Stop();

                        if (resp.IsSuccessStatusCode)
                        {
                            await Dispatcher.InvokeAsync(() =>
                            {
                                server.RealDelay = (int)sw.ElapsedMilliseconds;
                                server.Status = "OK";
                            });
                        }
                        else
                        {
                            await Dispatcher.InvokeAsync(() =>
                            {
                                server.RealDelay = null;
                                server.Status = $"HTTP {resp.StatusCode}";
                            });
                        }
                    }
                    catch
                    {
                        await Dispatcher.InvokeAsync(() =>
                        {
                            server.RealDelay = null;
                            server.Status = "Таймаут";
                        });
                    }
                    finally
                    {
                        semaphore.Release();
                        int current = Interlocked.Increment(ref done);
                        await Dispatcher.InvokeAsync(() =>
                            StatusText.Text = $"Real Delay: {current}/{total}");
                    }
                }));
            }

            await Task.WhenAll(tasks);
            try { process.Kill(); } catch { }
            RefreshSort();

            StatusText.Text = "Real Delay завершён. Можно запускать Speedtest Топ-10.";
            SetTestButtonsEnabled(true);
        }

        // ==================== SPEEDTEST ====================

        private async void SpeedButton_Click(object sender, RoutedEventArgs e)
        {
            if (_servers.Count == 0)
            {
                StatusText.Text = "Сначала загрузите подписку.";
                return;
            }

            var topServers = _servers
                .Where(s => s.RealDelay.HasValue)
                .OrderBy(s => s.RealDelay!.Value)
                .Take(10)
                .ToList();

            if (topServers.Count == 0)
            {
                StatusText.Text = "Нет серверов с успешным Real Delay. Сначала выполните Real Delay.";
                return;
            }

            await RunSpeedTestAsync(topServers);
        }

        private async void SpeedSelectedButton_Click(object sender, RoutedEventArgs e)
        {
            if (ServerGrid.SelectedItem is not ServerItem selected)
            {
                StatusText.Text = "Выберите сервер в таблице.";
                return;
            }

            await RunSpeedTestAsync(new List<ServerItem> { selected });
        }

        private async Task RunSpeedTestAsync(List<ServerItem> targetServers)
        {
            SetTestButtonsEnabled(false);
            StatusText.Text = "Запуск Xray для Speedtest...";

            string xrayPath = Path.Combine(AppContext.BaseDirectory, "xray.exe");
            if (!File.Exists(xrayPath))
            {
                StatusText.Text = $"Не найден xray.exe! Положите его в: {AppContext.BaseDirectory}";
                SetTestButtonsEnabled(true);
                return;
            }

            int basePort = 22000;
            string configPath = Path.Combine(Path.GetTempPath(), "xray_speed_test.json");
            string configJson = BuildBatchTestConfig(targetServers, basePort);
            await File.WriteAllTextAsync(configPath, configJson);

            using var process = StartXray(xrayPath, configPath);
            await Task.Delay(600);

            if (process.HasExited)
            {
                StatusText.Text = "Xray завершился с ошибкой при старте Speedtest.";
                SetTestButtonsEnabled(true);
                return;
            }

            int done = 0;
            for (int i = 0; i < targetServers.Count; i++)
            {
                var server = targetServers[i];
                int localPort = basePort + i;

                await Dispatcher.InvokeAsync(() =>
                {
                    server.Speed = null;
                    server.Status = "Speedtest...";
                });

                try
                {
                    using var handler = new SocketsHttpHandler
                    {
                        Proxy = new WebProxy($"http://127.0.0.1:{localPort}"),
                        ConnectTimeout = TimeSpan.FromSeconds(5)
                    };
                    using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };

                    var sw = Stopwatch.StartNew();
                    using var resp = await client.GetAsync("https://proof.ovh.net/files/10Mb.dat");
                    byte[] data = await resp.Content.ReadAsByteArrayAsync();
                    sw.Stop();

                    double mbps = (data.Length * 8.0) / sw.Elapsed.TotalSeconds / 1_000_000.0;
                    await Dispatcher.InvokeAsync(() =>
                    {
                        server.Speed = Math.Round(mbps, 1);
                        server.Status = "OK";
                    });
                }
                catch
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        server.Speed = null;
                        server.Status = "Ошибка Speedtest";
                    });
                }

                done++;
                await Dispatcher.InvokeAsync(() =>
                    StatusText.Text = $"Speedtest: {done}/{targetServers.Count}");
            }

            try { process.Kill(); } catch { }
            RefreshSort();

            StatusText.Text = "Speedtest завершён.";
            SetTestButtonsEnabled(true);
        }

        private void SetTestButtonsEnabled(bool enabled)
        {
            PingButton.IsEnabled = enabled;
            RealDelayButton.IsEnabled = enabled;
            SpeedButton.IsEnabled = enabled;
            SpeedSelectedButton.IsEnabled = enabled;
        }

        // ==================== ИСКЛЮЧЕНИЯ ====================

        private async void AddExceptionButton_Click(object sender, RoutedEventArgs e)
        {
            await AddExceptionAsync(ExceptionBox.Text);
        }

        private async void ExceptionBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                await AddExceptionAsync(ExceptionBox.Text);
                e.Handled = true;
            }
        }

        private async Task AddExceptionAsync(string raw)
        {
            string item = raw.Trim();
            if (string.IsNullOrEmpty(item)) return;

            if (!_exceptions.Any(x => x.Equals(item, StringComparison.OrdinalIgnoreCase)))
            {
                _exceptions.Add(item);
            }
            ExceptionBox.Text = "";

            if (_isPacConnected)
            {
                await ReapplyPacConnectionAsync();
            }
        }

        private async void RemoveExceptionButton_Click(object sender, RoutedEventArgs e)
        {
            if (ExceptionList.SelectedItem is string selected)
            {
                _exceptions.Remove(selected);
                if (_isPacConnected)
                {
                    await ReapplyPacConnectionAsync();
                }
            }
        }

        // ==================== ПОДКЛЮЧЕНИЕ / РЕЖИМЫ ====================

        private async void ConnectButton_Click(object sender, RoutedEventArgs e)
        {
            int mode = ModeCombo.SelectedIndex;

            if (mode == 2)
            {
                DisconnectAndClearProxy();
                return;
            }

            if (mode == 1)
            {
                StatusText.Text = "TUN-режим добавим следующим шагом (нужен wintun.dll и манифест администратора). Пока используйте PAC.";
                return;
            }

            if (ServerGrid.SelectedItem is not ServerItem selected)
            {
                StatusText.Text = "Выберите сервер в таблице для подключения.";
                return;
            }

            await ConnectPacAsync(selected);
        }

        private void DisconnectButton_Click(object sender, RoutedEventArgs e)
        {
            DisconnectAndClearProxy();
        }

        private async void ModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded) return;

            if (ModeCombo.SelectedIndex == 2)
            {
                DisconnectAndClearProxy();
            }
        }

        private async Task ConnectPacAsync(ServerItem selected)
        {
            string xrayPath = Path.Combine(AppContext.BaseDirectory, "xray.exe");
            if (!File.Exists(xrayPath))
            {
                StatusText.Text = $"Не найден xray.exe! Положите его в: {AppContext.BaseDirectory}";
                return;
            }

            ConnectButton.IsEnabled = false;
            DisconnectButton.IsEnabled = false;
            StatusText.Text = $"Подключение к {selected.Name} (PAC)...";

            try
            {
                // 1. Сгенерировать PAC и поднять локальный HTTP-сервер PAC
                _currentPacContent = BuildPacFile();
                StartPacServer();

                // 2. Сгенерировать и запустить Xray
                string configPath = Path.Combine(Path.GetTempPath(), "xray_runtime.json");
                string configJson = BuildRuntimeConfig(selected);
                await File.WriteAllTextAsync(configPath, configJson);

                StopRuntimeXray();
                if (!IsPortFree(LocalHttpProxyPort))
                {
                    StatusText.Text = $"Порт {LocalHttpProxyPort} уже занят другим процессом (возможно, v2rayN). Закройте его и попробуйте снова.";
                    return;
                }
                _xrayRuntimeProcess = StartXray(xrayPath, configPath);
                await Task.Delay(600);

                if (_xrayRuntimeProcess.HasExited)
                {
                    string stderr = await _xrayRuntimeProcess.StandardError.ReadToEndAsync();
                    string stdout = await _xrayRuntimeProcess.StandardOutput.ReadToEndAsync();
                    StatusText.Text = $"Xray упал. stderr: {stderr} | stdout: {stdout}";
                    StopRuntimeXray();
                    return;
                }

                // 3. Прописать системный PAC в реестр Windows
                ApplyPacToSystem();
                _isPacConnected = true;

                StatusText.Text = $"Подключено: {selected.Name} | PAC: http://127.0.0.1:{LocalPacServerPort}/proxy.pac | Прокси: 127.0.0.1:{LocalHttpProxyPort}";
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Ошибка подключения: {ex.Message}";
                DisconnectAndClearProxy();
            }
            finally
            {
                ConnectButton.IsEnabled = true;
                DisconnectButton.IsEnabled = true;
            }
        }

        private static bool IsPortFree(int port)
        {
            try
            {
                var listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start();
                listener.Stop();
                return true;
            }
            catch
            {
                return false;
            }
        }

        private async Task ReapplyPacConnectionAsync()
        {
            if (ServerGrid.SelectedItem is not ServerItem selected)
                return;

            StatusText.Text = "Обновление исключений и перезапуск PAC...";
            await ConnectPacAsync(selected);
        }

        private void DisconnectAndClearProxy()
        {
            StopRuntimeXray();
            StopPacServer();
            ClearSystemProxy();
            _isPacConnected = false;
            StatusText.Text = "VPN выключен. Системный прокси очищен.";
        }

        private void StopRuntimeXray()
        {
            if (_xrayRuntimeProcess != null)
            {
                try
                {
                    if (!_xrayRuntimeProcess.HasExited)
                        _xrayRuntimeProcess.Kill(entireProcessTree: true);
                }
                catch { }
                _xrayRuntimeProcess.Dispose();
                _xrayRuntimeProcess = null;
            }
        }

        // ==================== ЛОКАЛЬНЫЙ PAC-СЕРВЕР ====================

        private void StartPacServer()
        {
            StopPacServer();
            _pacServerCts = new CancellationTokenSource();
            var token = _pacServerCts.Token;

            Task.Run(async () =>
            {
                try
                {
                    var listener = new TcpListener(IPAddress.Loopback, LocalPacServerPort);
                    listener.Start();

                    while (!token.IsCancellationRequested)
                    {
                        var client = await listener.AcceptTcpClientAsync(token);
                        _ = Task.Run(() => HandlePacClient(client), token);
                    }
                }
                catch { }
            }, token);
        }

        private void HandlePacClient(TcpClient client)
        {
            try
            {
                using (client)
                {
                    client.ReceiveTimeout = 2000;
                    client.SendTimeout = 2000;
                    var stream = client.GetStream();

                    byte[] buffer = new byte[2048];
                    int read = stream.Read(buffer, 0, buffer.Length);
                    string request = Encoding.ASCII.GetString(buffer, 0, read);

                    bool isPacRequest = request.StartsWith("GET /proxy.pac", StringComparison.OrdinalIgnoreCase);

                    byte[] body = isPacRequest
                        ? Encoding.UTF8.GetBytes(_currentPacContent)
                        : Encoding.UTF8.GetBytes("Not Found");

                    string header = isPacRequest
                        ? $"HTTP/1.1 200 OK\r\nContent-Type: application/x-ns-proxy-autoconfig; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"
                        : $"HTTP/1.1 404 Not Found\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";

                    byte[] headerBytes = Encoding.ASCII.GetBytes(header);
                    stream.Write(headerBytes, 0, headerBytes.Length);
                    stream.Write(body, 0, body.Length);
                }
            }
            catch { }
        }

        private void StopPacServer()
        {
            try { _pacServerCts?.Cancel(); } catch { }
            try { _pacServerCts?.Dispose(); } catch { }
            _pacServerCts = null;
        }

        // ==================== СИСТЕМНЫЙ ПРОКСИ (РЕЕСТР) ====================

        private static void ApplyPacToSystem()
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Internet Settings", writable: true);
            if (key == null) return;

            key.SetValue("AutoConfigURL", $"http://127.0.0.1:{LocalPacServerPort}/proxy.pac", RegistryValueKind.String);
            key.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
            key.SetValue("ProxyServer", $"127.0.0.1:{LocalHttpProxyPort}", RegistryValueKind.String);

            InternetSetOption(IntPtr.Zero, INTERNET_OPTION_SETTINGS_CHANGED, IntPtr.Zero, 0);
            InternetSetOption(IntPtr.Zero, INTERNET_OPTION_REFRESH, IntPtr.Zero, 0);
        }

        private static void ClearSystemProxy()
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Internet Settings", writable: true);
            if (key == null) return;

            key.DeleteValue("AutoConfigURL", throwOnMissingValue: false);
            key.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
            key.DeleteValue("ProxyServer", throwOnMissingValue: false);

            InternetSetOption(IntPtr.Zero, INTERNET_OPTION_SETTINGS_CHANGED, IntPtr.Zero, 0);
            InternetSetOption(IntPtr.Zero, INTERNET_OPTION_REFRESH, IntPtr.Zero, 0);
        }

        // ==================== ГЕНЕРАЦИЯ PAC И XRAY CONFIG ====================

        private string BuildPacFile()
        {
            var (domains, ips) = SplitExceptions(_exceptions);

            string domainsJson = JsonSerializer.Serialize(domains);
            string ipsJson = JsonSerializer.Serialize(ips);

            return $$"""
function FindProxyForURL(url, host) {
    host = host.toLowerCase();

    if (host === "localhost" || isPlainHostName(host) || host === "127.0.0.1" || host === "::1") {
        return "DIRECT";
    }

    var excludeDomains = {{domainsJson}};
    for (var i = 0; i < excludeDomains.length; i++) {
        var d = excludeDomains[i].toLowerCase();
        if (d.indexOf("*") >= 0) {
            if (shExpMatch(host, d)) return "DIRECT";
        } else {
            var clean = d.replace(/^\*\./, "");
            if (host === clean || dnsDomainIs(host, "." + clean)) return "DIRECT";
        }
    }

    var excludeIps = {{ipsJson}};
    if (excludeIps.length > 0) {
        var ip = isIpv4(host) ? host : null;
        if (!ip) {
            try { ip = dnsResolve(host); } catch (e) { ip = null; }
        }
        if (ip && isIpv4(ip)) {
            for (var j = 0; j < excludeIps.length; j++) {
                if (inCidr(ip, excludeIps[j])) return "DIRECT";
            }
        }
    }

    return "PROXY 127.0.0.1:{{LocalHttpProxyPort}}";
}

function isIpv4(s) {
    return /^\d{1,3}(\.\d{1,3}){3}$/.test(s);
}

function ipToInt(ip) {
    var p = ip.split(".");
    if (p.length !== 4) return null;
    var n = 0;
    for (var i = 0; i < 4; i++) {
        var x = parseInt(p[i], 10);
        if (isNaN(x) || x < 0 || x > 255) return null;
        n = (n << 8) | x;
    }
    return n >>> 0;
}

function inCidr(ip, cidr) {
    var parts = cidr.split("/");
    var base = ipToInt(parts[0]);
    var maskBits = parts.length > 1 ? parseInt(parts[1], 10) : 32;
    var ipNum = ipToInt(ip);
    if (base === null || ipNum === null || isNaN(maskBits) || maskBits < 0 || maskBits > 32) return false;
    var mask = maskBits === 0 ? 0 : (0xFFFFFFFF << (32 - maskBits)) >>> 0;
    return (ipNum & mask) === (base & mask);
}
""";
        }

        private static (List<string> domains, List<string> ips) SplitExceptions(IEnumerable<string> items)
        {
            var domains = new List<string>();
            var ips = new List<string>();

            foreach (var raw in items)
            {
                string s = raw.Trim();
                if (string.IsNullOrEmpty(s)) continue;

                if (s.Contains('/') || s.Contains(':') || IsIpv4(s))
                    ips.Add(s);
                else
                    domains.Add(s);
            }

            // Всегда исключаем локальные сети в маршрутизации
            string[] privateIps =
            {
                "127.0.0.0/8", "10.0.0.0/8", "172.16.0.0/12",
                "192.168.0.0/16", "169.254.0.0/16"
            };
            foreach (var p in privateIps)
                if (!ips.Contains(p))
                    ips.Add(p);

            return (domains, ips);
        }

        private static bool IsIpv4(string s)
        {
            return IPAddress.TryParse(s, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork;
        }

        private string BuildRuntimeConfig(ServerItem selected)
        {
            var (domains, ips) = SplitExceptions(_exceptions);

            var inbounds = new JsonArray(
                new JsonObject
                {
                    ["tag"] = "http-in",
                    ["listen"] = "127.0.0.1",
                    ["port"] = LocalHttpProxyPort,
                    ["protocol"] = "http"
                },
                new JsonObject
                {
                    ["tag"] = "socks-in",
                    ["listen"] = "127.0.0.1",
                    ["port"] = LocalSocksProxyPort,
                    ["protocol"] = "socks",
                    ["settings"] = new JsonObject
                    {
                        ["auth"] = "noauth",
                        ["udp"] = true,
                        ["ip"] = "127.0.0.1"
                    }
                }
            );

            // Первый outbound — тот, куда пойдёт трафик по умолчанию
            var outbounds = new JsonArray
                {
                    BuildVlessOutboundNoMask(selected, "proxy"),   // <-- без finalmask
                    new JsonObject
                    {
                        ["tag"] = "direct",
                        ["protocol"] = "freedom"
                    }
                };

            var rules = new JsonArray();

            if (ips.Count > 0)
            {
                var ipArr = new JsonArray();
                foreach (var ip in ips) ipArr.Add(ip);
                rules.Add(new JsonObject
                {
                    ["type"] = "field",
                    ["ip"] = ipArr,
                    ["outboundTag"] = "direct"
                });
            }

            if (domains.Count > 0)
            {
                var domArr = new JsonArray();
                foreach (var d in domains)
                {
                    string clean = d.StartsWith("*.", StringComparison.Ordinal) ? d[2..] : d;
                    domArr.Add($"domain:{clean}");
                }
                rules.Add(new JsonObject
                {
                    ["type"] = "field",
                    ["domain"] = domArr,
                    ["outboundTag"] = "direct"
                });
            }

            var root = new JsonObject
            {
                ["log"] = new JsonObject { ["loglevel"] = "warning" },
                ["inbounds"] = inbounds,
                ["outbounds"] = outbounds,
                ["routing"] = new JsonObject { ["rules"] = rules }
            };

            return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        }

        // ==================== ВСПОМОГАТЕЛЬНЫЕ ====================

        private void RefreshSort()
        {
            CollectionViewSource.GetDefaultView(ServerGrid.ItemsSource)?.Refresh();
        }

        private static Process StartXray(string xrayPath, string configPath)
        {
            var psi = new ProcessStartInfo
            {
                FileName = xrayPath,
                Arguments = $"run -c \"{configPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            return Process.Start(psi)!;
        }

        private static string BuildBatchTestConfig(IList<ServerItem> servers, int basePort)
        {
            var inbounds = new JsonArray();
            var outbounds = new JsonArray();
            var rules = new JsonArray();

            outbounds.Add(new JsonObject
            {
                ["tag"] = "direct",
                ["protocol"] = "freedom"
            });

            for (int i = 0; i < servers.Count; i++)
            {
                var s = servers[i];
                int port = basePort + i;

                inbounds.Add(new JsonObject
                {
                    ["tag"] = $"in_{i}",
                    ["listen"] = "127.0.0.1",
                    ["port"] = port,
                    ["protocol"] = "http"
                });

                outbounds.Add(BuildVlessOutboundNoMask(s, $"out_{i}"));

                rules.Add(new JsonObject
                {
                    ["type"] = "field",
                    ["inboundTag"] = new JsonArray($"in_{i}"),
                    ["outboundTag"] = $"out_{i}"
                });
            }

            var root = new JsonObject
            {
                ["log"] = new JsonObject { ["loglevel"] = "warning" },
                ["inbounds"] = inbounds,
                ["outbounds"] = outbounds,
                ["routing"] = new JsonObject { ["rules"] = rules }
            };

            return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        }

        private static JsonObject BuildVlessOutbound(ServerItem s, string tag)
        {
            var user = new JsonObject
            {
                ["id"] = s.Uuid,
                ["encryption"] = "none"
            };
            if (!string.IsNullOrEmpty(s.Flow))
                user["flow"] = s.Flow;

            var streamSettings = new JsonObject
            {
                ["network"] = string.IsNullOrEmpty(s.Type) ? "tcp" : s.Type,
                ["security"] = string.IsNullOrEmpty(s.Security) ? "reality" : s.Security
            };

            if (streamSettings["security"]!.ToString() == "reality")
            {
                streamSettings["realitySettings"] = new JsonObject
                {
                    ["show"] = false,
                    ["fingerprint"] = string.IsNullOrEmpty(s.Fingerprint) ? "chrome" : s.Fingerprint,
                    ["serverName"] = s.Sni,
                    ["publicKey"] = s.Pbk,
                    ["shortId"] = s.Sid,
                    ["spiderX"] = ""
                };
            }

            if (!string.IsNullOrWhiteSpace(s.FinalMask))
            {
                try
                {
                    var fmNode = JsonNode.Parse(s.FinalMask);
                    if (fmNode != null)
                        streamSettings["finalmask"] = fmNode;
                }
                catch { }
            }

            return new JsonObject
            {
                ["tag"] = tag,
                ["protocol"] = "vless",
                ["settings"] = new JsonObject
                {
                    ["vnext"] = new JsonArray(new JsonObject
                    {
                        ["address"] = s.Host,
                        ["port"] = s.Port,
                        ["users"] = new JsonArray(user)
                    })
                },
                ["streamSettings"] = streamSettings
            };
        }

        private static JsonObject BuildVlessOutboundNoMask(ServerItem s, string tag)
        {
            var user = new JsonObject
            {
                ["id"] = s.Uuid,
                ["encryption"] = "none"
            };
            if (!string.IsNullOrEmpty(s.Flow))
                user["flow"] = s.Flow;

            var streamSettings = new JsonObject
            {
                ["network"] = string.IsNullOrEmpty(s.Type) ? "tcp" : s.Type,
                ["security"] = string.IsNullOrEmpty(s.Security) ? "reality" : s.Security
            };

            if (streamSettings["security"]!.ToString() == "reality")
            {
                streamSettings["realitySettings"] = new JsonObject
                {
                    ["show"] = false,
                    ["fingerprint"] = string.IsNullOrEmpty(s.Fingerprint) ? "chrome" : s.Fingerprint,
                    ["serverName"] = s.Sni,
                    ["publicKey"] = s.Pbk,
                    ["shortId"] = s.Sid,
                    ["spiderX"] = ""
                };
            }

            // finalmask намеренно не добавляем

            return new JsonObject
            {
                ["tag"] = tag,
                ["protocol"] = "vless",
                ["settings"] = new JsonObject
                {
                    ["vnext"] = new JsonArray(new JsonObject
                    {
                        ["address"] = s.Host,
                        ["port"] = s.Port,
                        ["users"] = new JsonArray(user)
                    })
                },
                ["streamSettings"] = streamSettings
            };
        }

        // ==================== ПАРСИНГ ПОДПИСКИ ====================

        private static string DecodeSubscription(string raw)
        {
            string trimmed = raw.Trim();
            if (trimmed.Contains("vless://") || trimmed.Contains("vmess://") || trimmed.Contains("trojan://"))
                return trimmed;

            string b64 = trimmed.Replace("-", "+").Replace("_", "/");
            int mod = b64.Length % 4;
            if (mod > 0) b64 = b64.PadRight(b64.Length + (4 - mod), '=');

            byte[] bytes = Convert.FromBase64String(b64);
            return Encoding.UTF8.GetString(bytes);
        }

        private static List<ServerItem> ParseVlessLines(string text)
        {
            var result = new List<ServerItem>();
            var lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);

            foreach (var line in lines)
            {
                string s = line.Trim();
                if (!s.StartsWith("vless://", StringComparison.OrdinalIgnoreCase))
                    continue;

                try
                {
                    if (Uri.TryCreate(s, UriKind.Absolute, out var uri))
                    {
                        var query = ParseQuery(uri.Query);
                        query.TryGetValue("security", out var security);
                        query.TryGetValue("sni", out var sni);
                        query.TryGetValue("flow", out var flow);
                        query.TryGetValue("pbk", out var pbk);
                        query.TryGetValue("sid", out var sid);
                        query.TryGetValue("fp", out var fp);
                        query.TryGetValue("fm", out var fm);
                        query.TryGetValue("type", out var type);

                        string name = Uri.UnescapeDataString(uri.Fragment.TrimStart('#'));
                        if (string.IsNullOrWhiteSpace(name))
                            name = $"{uri.Host}:{uri.Port}";

                        result.Add(new ServerItem
                        {
                            Name = name,
                            Host = uri.Host,
                            Port = uri.Port,
                            Uuid = uri.UserInfo,
                            Security = security ?? "",
                            Sni = sni ?? "",
                            Flow = flow ?? "",
                            Pbk = pbk ?? "",
                            Sid = sid ?? "",
                            Fingerprint = fp ?? "",
                            FinalMask = fm ?? "",
                            Type = type ?? "tcp",
                            RawLink = s
                        });
                    }
                }
                catch { }
            }
            return result;
        }

        private static Dictionary<string, string> ParseQuery(string query)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(query)) return dict;

            string q = query.TrimStart('?');
            foreach (var part in q.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int idx = part.IndexOf('=');
                if (idx < 0) continue;
                string key = Uri.UnescapeDataString(part[..idx]);
                string val = Uri.UnescapeDataString(part[(idx + 1)..]);
                dict[key] = val;
            }
            return dict;
        }
    }

    public class ServerItem : INotifyPropertyChanged
    {
        public string Name { get; set; } = "";
        public string Host { get; set; } = "";
        public int Port { get; set; }
        public string Uuid { get; set; } = "";
        public string Security { get; set; } = "";
        public string Sni { get; set; } = "";
        public string Flow { get; set; } = "";
        public string Pbk { get; set; } = "";
        public string Sid { get; set; } = "";
        public string Fingerprint { get; set; } = "";
        public string FinalMask { get; set; } = "";
        public string Type { get; set; } = "tcp";
        public string RawLink { get; set; } = "";

        private int? _ping;
        public int? Ping
        {
            get => _ping;
            set { _ping = value; OnPropertyChanged(nameof(Ping)); }
        }

        private int? _realDelay;
        public int? RealDelay
        {
            get => _realDelay;
            set { _realDelay = value; OnPropertyChanged(nameof(RealDelay)); }
        }

        private double? _speed;
        public double? Speed
        {
            get => _speed;
            set { _speed = value; OnPropertyChanged(nameof(Speed)); }
        }

        private string _status = "Готов";
        public string Status
        {
            get => _status;
            set { _status = value; OnPropertyChanged(nameof(Status)); }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged(string prop) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    }
}