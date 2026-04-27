using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HttpMonitor
{
    public partial class MainWindow : Window
    {
        private HttpListener? _listener;
        private CancellationTokenSource? _cts;
        private bool _isRunning;
        private readonly HttpClient _httpClient = new HttpClient();
        
        private int _getCount;
        private int _postCount;
        private DateTime _startTime;
        private readonly ConcurrentDictionary<Guid, string> _messages = new();
        private readonly List<string> _logBuffer = new();
        private readonly object _logLock = new object();

        public MainWindow()
        {
            InitializeComponent();
        }

        private void StartStopButton_Click(object? sender, RoutedEventArgs e)
        {
            if (!_isRunning)
            {
                if (!int.TryParse(PortTextBox.Text, out int port) || port < 1 || port > 65535)
                {
                    LogMessage("Ошибка: неверный порт. Используйте порт от 1 до 65535");
                    return;
                }

                try
                {
                    StartServer(port);
                    StartStopButton.Content = "Остановить сервер";
                    ServerStatusText.Text = $"Статус: Запущен на порту {port}";
                    _isRunning = true;
                    _startTime = DateTime.Now;
                    LogMessage($"Сервер запущен на порту {port}");
                }
                catch (HttpListenerException ex) when (ex.ErrorCode == 48)
                {
                    LogMessage($"Ошибка: Порт {port} уже используется. Попробуйте другой порт.");
                }
                catch (Exception ex)
                {
                    LogMessage($"Ошибка запуска: {ex.Message}");
                }
            }
            else
            {
                StopServer();
                StartStopButton.Content = "Запустить сервер";
                ServerStatusText.Text = "Статус: Остановлен";
                _isRunning = false;
                LogMessage("Сервер остановлен");
            }
        }

        private void StartServer(int port)
        {
            _listener = new HttpListener();
            _listener.Prefixes.Add($"http://localhost:{port}/");
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();

            _cts = new CancellationTokenSource();
            
            Task.Run(() => ProcessRequests(_cts.Token));
            
            Task.Run(async () =>
            {
                while (!_cts.Token.IsCancellationRequested)
                {
                    await Task.Delay(1000);
                    await Dispatcher.UIThread.InvokeAsync(UpdateStats);
                }
            });
        }

        private void StopServer()
        {
            try
            {
                _cts?.Cancel();
                _listener?.Stop();
                _listener?.Close();
            }
            catch (Exception ex)
            {
                LogMessage($"Ошибка при остановке сервера: {ex.Message}");
            }
            finally
            {
                _listener = null;
            }
        }

        private async Task ProcessRequests(CancellationToken token)
        {
            while (!token.IsCancellationRequested && _listener?.IsListening == true)
            {
                try
                {
                    var contextTask = _listener.GetContextAsync();
                    
                    // Ждем с возможностью отмены
                    using var registration = token.Register(() => _listener.Stop());
                    
                    try
                    {
                        var context = await contextTask;
                        _ = Task.Run(() => HandleRequest(context), token);
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                    catch (HttpListenerException)
                    {
                        break;
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (InvalidOperationException)
                {
                    break;
                }
            }
        }

        private async Task HandleRequest(HttpListenerContext context)
        {
            var request = context.Request;
            var response = context.Response;

            try
            {
                LogRequest(request);

                if (request.HttpMethod == "GET")
                {
                    Interlocked.Increment(ref _getCount);
                    await HandleGetRequest(context);
                }
                else if (request.HttpMethod == "POST")
                {
                    Interlocked.Increment(ref _postCount);
                    await HandlePostRequest(context);
                }
                else
                {
                    response.StatusCode = 405;
                    response.Close();
                }
            }
            catch (Exception ex)
            {
                await Dispatcher.UIThread.InvokeAsync(() => 
                    LogMessage($"Ошибка обработки запроса: {ex.Message}"));
            }
        }

        private async Task HandleGetRequest(HttpListenerContext context)
        {
            var response = context.Response;
            var stats = new
            {
                getCount = _getCount,
                postCount = _postCount,
                uptime = (DateTime.Now - _startTime).ToString(@"hh\:mm\:ss"),
                messagesCount = _messages.Count
            };

            var json = JsonSerializer.Serialize(stats);
            var buffer = Encoding.UTF8.GetBytes(json);

            response.ContentType = "application/json";
            response.ContentLength64 = buffer.Length;
            await response.OutputStream.WriteAsync(buffer);
            response.Close();
        }

        private async Task HandlePostRequest(HttpListenerContext context)
        {
            var request = context.Request;
            var response = context.Response;

            using var reader = new StreamReader(request.InputStream, request.ContentEncoding);
            var body = await reader.ReadToEndAsync();

            var messageId = Guid.NewGuid();
            _messages.TryAdd(messageId, body);

            var result = new { id = messageId.ToString(), message = "Сообщение сохранено" };
            var json = JsonSerializer.Serialize(result);
            var buffer = Encoding.UTF8.GetBytes(json);

            response.ContentType = "application/json";
            response.ContentLength64 = buffer.Length;
            await response.OutputStream.WriteAsync(buffer);
            response.Close();
        }

        private void LogRequest(HttpListenerRequest request)
        {
            string? body = null;
            if (request.HasEntityBody)
            {
                try
                {
                    using var reader = new StreamReader(request.InputStream, request.ContentEncoding);
                    body = reader.ReadToEnd();
                }
                catch
                {
                    body = "[не удалось прочитать тело]";
                }
            }

            var log = $"[{DateTime.Now:HH:mm:ss}] {request.HttpMethod} {request.Url} | Body: {body ?? "нет"}";
            
            lock (_logLock)
            {
                _logBuffer.Add(log);
                if (_logBuffer.Count > 100)
                    _logBuffer.RemoveAt(0);
            }

            try
            {
                File.AppendAllText("logs.txt", log + Environment.NewLine);
            }
            catch { /* игнорируем ошибки записи в файл */ }

            Dispatcher.UIThread.InvokeAsync(() =>
            {
                LogTextBox.Text = string.Join(Environment.NewLine, _logBuffer);
                if (LogTextBox.Text.Length > 0)
                    LogTextBox.CaretIndex = LogTextBox.Text.Length;
            });
        }

        private void LogMessage(string message)
        {
            var log = $"[{DateTime.Now:HH:mm:ss}] {message}";
            
            lock (_logLock)
            {
                _logBuffer.Add(log);
                if (_logBuffer.Count > 100)
                    _logBuffer.RemoveAt(0);
            }

            Dispatcher.UIThread.InvokeAsync(() =>
            {
                LogTextBox.Text = string.Join(Environment.NewLine, _logBuffer);
                if (LogTextBox.Text.Length > 0)
                    LogTextBox.CaretIndex = LogTextBox.Text.Length;
            });
        }

        private void UpdateStats()
        {
            var uptime = DateTime.Now - _startTime;
            StatsText.Text = $"GET: {_getCount} | POST: {_postCount} | Время работы: {uptime:hh\\:mm\\:ss}";
        }

        private async void SendButton_Click(object? sender, RoutedEventArgs e)
        {
            try
            {
                var url = UrlTextBox.Text;
                if (string.IsNullOrWhiteSpace(url))
                {
                    ResponseTextBox.Text = "Ошибка: Введите URL";
                    return;
                }

                var method = ((ComboBoxItem)MethodComboBox.SelectedItem!).Content?.ToString();
                var body = RequestBodyTextBox.Text ?? string.Empty;

                HttpResponseMessage response;
                if (method == "GET")
                {
                    response = await _httpClient.GetAsync(url);
                }
                else
                {
                    var content = new StringContent(body, Encoding.UTF8, "application/json");
                    response = await _httpClient.PostAsync(url, content);
                }

                var responseBody = await response.Content.ReadAsStringAsync();
                ResponseTextBox.Text = $"Статус: {(int)response.StatusCode} {response.StatusCode}\n\n{responseBody}";
            }
            catch (HttpRequestException ex)
            {
                ResponseTextBox.Text = $"Ошибка соединения: {ex.Message}";
            }
            catch (Exception ex)
            {
                ResponseTextBox.Text = $"Ошибка: {ex.Message}";
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            StopServer();
            _httpClient.Dispose();
            base.OnClosed(e);
        }
    }
}