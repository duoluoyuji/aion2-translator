using System.Text;
using System.Text.Json;
using AionTranslator.Core.Game;

// 独立读取进程：主程序启动它，它负责读游戏内存，把新聊天一行一条 JSON 打到 stdout。
// 为什么要独立进程：实测这台机器上“新起的进程”能读游戏堆内存，而长驻的 WPF 主程序会被拒绝读取。
// 用法： AION2ChatReader.exe [--interval 800] [--file 输出文件]

Console.OutputEncoding = new UTF8Encoding(false);

var intervalMs = 800;
var outFile = "";
for (var i = 0; i < args.Length; i++)
{
    if (args[i] == "--interval" && i + 1 < args.Length && int.TryParse(args[i + 1], out var v) && v >= 100) intervalMs = v;
    else if (args[i] == "--file" && i + 1 < args.Length) outFile = args[i + 1];
}

void Emit(string json)
{
    Console.WriteLine(json);
    Console.Out.Flush();
    if (outFile.Length > 0)
    {
        try { File.AppendAllText(outFile, json + Environment.NewLine, new UTF8Encoding(false)); } catch { }
    }
}

Emit(JsonSerializer.Serialize(new { type = "hello", pid = Environment.ProcessId, interval = intervalMs }));

Aion2GameReader? reader = null;
for (var attempt = 1; attempt <= 30 && reader is null; attempt++)
{
    reader = Aion2GameReader.TryAttach(out var error);
    if (reader is null)
    {
        Emit(JsonSerializer.Serialize(new { type = "error", stage = "attach", attempt, message = error }));
        Thread.Sleep(2000);
    }
}
if (reader is null)
{
    Emit(JsonSerializer.Serialize(new { type = "fatal", message = "无法连接游戏进程" }));
    return 1;
}

Emit(JsonSerializer.Serialize(new { type = "attached", layout = reader.Profile.Name, pid = reader.ProcessId }));

var seen = new HashSet<string>(StringComparer.Ordinal);
var queue = new Queue<string>();
var first = true;
var diagTick = 0;

while (true)
{
    try
    {
        var messages = reader.Snapshot();
        var note = reader.LastSnapshotNote;
        Emit(JsonSerializer.Serialize(new { type = "status", note }));

        if (messages.Count == 0)
        {
            diagTick++;
            if (diagTick >= 5)   // 每 5 轮（约 4 秒）吐一次链路体检
            {
                diagTick = 0;
                Emit(JsonSerializer.Serialize(new { type = "diag", content = reader.DiagnoseChain() }));
            }
        }
        else diagTick = 0;

        if (first && messages.Count > 0)
        {
            // 首轮只登记，不输出历史（避免一开软件就灌一堆旧消息）
            foreach (var m in messages) seen.Add(m.ChannelCode + ":" + m.Identity);
            first = false;
            continue;
        }
        first = false;

        foreach (var m in messages)
        {
            var key = m.ChannelCode + ":" + m.Identity;
            if (!seen.Add(key))
            {
                // 同一个 identity 的内容可能更新（译文追加），这里只在内容变化时再报一次
                continue;
            }
            Emit(JsonSerializer.Serialize(new
            {
                type = "message",
                speaker = m.Speaker,
                text = m.Text,
                channel = m.ChannelName,
                code = m.ChannelCode,
                identity = m.Identity,
            }));
        }
    }
    catch (Exception ex)
    {
        Emit(JsonSerializer.Serialize(new { type = "error", stage = "snapshot", message = ex.Message }));
    }

    Thread.Sleep(intervalMs);
}
