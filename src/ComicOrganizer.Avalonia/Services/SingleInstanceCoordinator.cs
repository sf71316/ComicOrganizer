using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;

namespace ComicOrganizer.Avalonia.Services;

/// <summary>
/// 單實例協調器（Named Mutex + 本機 NamedPipe IPC）：
/// - 確保同一資料目錄僅存在單一常駐進程，避免重開主程式捷徑時雙開互搶 cache.db。
/// - 次實例會透過 NamedPipe 將喚醒指令轉送給既有主實例（例如 <c>show-main</c> 或 <c>show-quick-search</c>）。
/// </summary>
public sealed class SingleInstanceCoordinator : IDisposable
{
    public const string CommandShowMain = "show-main";
    public const string CommandShowQuickSearch = "show-quick-search";

    private readonly string _mutexName;
    private readonly string _pipeName;
    private Mutex? _mutex;
    private CancellationTokenSource? _listenCts;
    private Task? _listenTask;
    private bool _disposed;

    public SingleInstanceCoordinator(string scopeKey)
    {
        string normalized = string.IsNullOrWhiteSpace(scopeKey)
            ? "default"
            : scopeKey.Trim().ToLowerInvariant();
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..16];
        _mutexName = $@"Local\ComicOrganizer_Avalonia_SingleInstance_{hash}";
        _pipeName = $"ComicOrganizer_Avalonia_Pipe_{hash}";
    }

    public bool IsPrimaryInstance { get; private set; }

    public event Action<string>? CommandReceived;

    /// <summary>嘗試取得主實例鎖並啟動背景 IPC 監聽；若已有實例執行中則回傳 <c>false</c>。</summary>
    public bool TryAcquirePrimary()
    {
        if (_disposed)
        {
            return false;
        }

        if (IsPrimaryInstance)
        {
            return true;
        }

        var mutex = new Mutex(initiallyOwned: true, name: _mutexName, out bool createdNew);
        if (!createdNew)
        {
            mutex.Dispose();
            return false;
        }

        _mutex = mutex;
        IsPrimaryInstance = true;
        _listenCts = new CancellationTokenSource();
        var ct = _listenCts.Token;
        _listenTask = Task.Run(() => ListenLoopAsync(ct), ct);
        return true;
    }

    /// <summary>由次實例呼叫，將喚醒指令傳送給已常駐的主實例。</summary>
    public bool TryNotifyPrimary(string command, int timeoutMs = 1500)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return false;
        }

        try
        {
            using var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.Out);
            client.Connect(timeoutMs);
            using var writer = new StreamWriter(client, Encoding.UTF8, leaveOpen: true) { AutoFlush = true };
            writer.WriteLine(command.Trim());
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task ListenLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !_disposed)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.In,
                    maxNumberOfServerInstances: 4,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(line))
                {
                    CommandReceived?.Invoke(line.Trim());
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                try
                {
                    await Task.Delay(120, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _listenCts?.Cancel();
        _listenCts?.Dispose();
        _listenCts = null;

        if (_mutex != null)
        {
            try
            {
                if (IsPrimaryInstance)
                {
                    _mutex.ReleaseMutex();
                }
            }
            catch
            {
            }

            _mutex.Dispose();
            _mutex = null;
        }

        IsPrimaryInstance = false;
    }
}
