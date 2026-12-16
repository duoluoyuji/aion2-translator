using AionTranslator.Core.Game;

namespace AionTranslator.UI;

/// <summary>从游戏内存读取公屏/队伍聊天，按频道去重后逐条推送。</summary>
public sealed class GameChatSource : IChatSource, IDisposable
{
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private readonly Queue<string> _seenOrder = new();
    private Aion2GameReader? _reader;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private string _status = "未连接";
    private string _lastNote = "";
    private bool _primed;
    /// <summary>启动时每个频道最多翻多少条历史（0=不翻历史）。</summary>
    private int _startupRecent = 0;

    public void SetStartupRecent(int count) => _startupRecent = Math.Max(0, count);
    private byte _channelCode;

    public event Action<IncomingChat>? Message;
    public event Action<string>? Note;
    public string Status => _status;

    /// <summary>最近抓到的聊天文本，用来判断自己发出去的话有没有真的出现在聊天里。</summary>
    public IReadOnlyList<string> RecentTexts()
    {
        try { return _reader?.Snapshot().Select(m => m.Text).ToList() ?? new List<string>(); }
        catch { return new List<string>(); }
    }

    /// <summary>界面上的频道名 → 游戏频道编号。</summary>
    public static byte ChannelCodeOf(string name) => name switch
    {
        "一般" => 1,
        "呐喊" => 2,
        "种族" => 3,
        "军团" => 4,
        "小队" => 5,
        "副本" => 6,
        "部队" => 7,
        "部队通知" => 8,
        "悄悄话" => 9,
        "活动" => 10,
        "全部" => 0,
        _ => 1,
    };

    public void SetChannelName(string channelName) => _channelCode = ChannelCodeOf(channelName);

    public async Task StartAsync(CancellationToken ct)
    {
        _status = "正在查找 AION2 客户端…";
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = _cts.Token;

        var error = "";
        var reader = await Task.Run(() => Aion2GameReader.TryAttach(out error), token).ConfigureAwait(false);
        if (reader is null)
        {
            _status = "没连上游戏：" + error;
            throw new InvalidOperationException(error);
        }
        _reader = reader;
        _status = reader.Status;
        // 预定位放到后台：只影响状态文字，绝不阻塞开始/停止
        _ = Task.Run(() =>
        {
            try
            {
                if (reader.PrimeLocate(out var primeNote))
                {
                    _status = reader.Status + " · 预定位 " + primeNote;
                    MainWindow.Log("预定位成功：" + primeNote);
                }
                else
                {
                    MainWindow.Log("预定位：" + primeNote);
                }
            }
            catch (Exception ex)
            {
                MainWindow.Log("预定位异常：" + ex.Message);
            }
        }, token);
        _loop = Task.Run(async () =>
        {
            long nextId = 1;
            var _poll = 0;
            var _lastBeat = DateTime.UtcNow;
            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (_reader is not null)
                    {
                        _poll++;
                        if ((DateTime.UtcNow - _lastBeat).TotalSeconds >= 10)
                        {
                            _lastBeat = DateTime.UtcNow;
                            MainWindow.Log("心跳：轮询 " + _poll + " 次，状态=" + _status + "，最近读取=" + _lastNote);
                        }
                        ReadViaReader(nextId, ref nextId);
                    }
                }
                catch (Exception ex)
                {
                    _status = "读取游戏内存出错：" + ex.Message;
                    MainWindow.Log("read snapshot error: " + ex.Message);
                }
                try
                {
                    await Task.Delay(800, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }, token);
    }

    private void ReadViaReader(long nextId, ref long counter)
    {
        var messages = _reader!.Snapshot();
        PublishNote(_reader.LastSnapshotNote);
        if (!_primed)
        {
            _primed = true;
            // 首轮历史裁剪：默认 0 条 —— 只从“启动之后的新消息”开始翻译，避免开软件就灌几百条给 AI
            // 按“总量”截取：只取最近 N 条，而不是每个频道各取 N 条
            messages = _startupRecent <= 0
                ? new List<GameMessage>()
                : messages.Skip(Math.Max(0, messages.Count - _startupRecent)).ToList();
        }
        foreach (var message in messages)
        {
            if (!Accept(message.ChannelCode + ":" + message.Identity)) continue;
            Message?.Invoke(new IncomingChat(counter++, message.Speaker, message.Text, message.ChannelName));
        }
    }

    private bool Accept(string key)
    {
        if (!_seen.Add(key)) return false;
        _seenOrder.Enqueue(key);
        while (_seenOrder.Count > 4096) _seen.Remove(_seenOrder.Dequeue());
        return true;
    }

    private void PublishNote(string note)
    {
        if (string.Equals(note, _lastNote, StringComparison.Ordinal)) return;
        _lastNote = note;
        MainWindow.Log("snapshot: " + note);
        try
        {
            Note?.Invoke(note);
        }
        catch
        {
            // 状态回调失败不影响读取
        }
    }

    public Task StopAsync()
    {
        _cts?.Cancel();
        try
        {
            _loop?.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // 停止时忽略等待异常
        }
        var stopped = _loop is null || _loop.IsCompleted;
        _loop = null;
        if (stopped)
        {
            _reader?.Dispose();
        }
        else
        {
            // 循环没在超时内结束：这时释放句柄会让在飞的读取抛 ObjectDisposedException，
            // 交给 GC 回收（每次开始都会新建，不影响功能）。
            MainWindow.Log("读取循环未在超时内结束，本次不主动释放句柄");
        }
        _reader = null;
        _status = "已停止";
        return Task.CompletedTask;
    }

    public void Dispose() => StopAsync();
}
