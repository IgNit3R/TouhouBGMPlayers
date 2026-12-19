using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using ThbgmPlayer.Audio;
using ThbgmPlayer.Core;
using ThbgmPlayer.Data;
using static ThbgmPlayer.Core.OpusDecoderMode;

if (args.Length == 0)
{
    Console.Error.WriteLine("OpusCheck <新典游戏根目录> [--fallback]");
    return 2;
}

var game = TrackIndex.ById["th06nc"];
AppSettings.Current.Paths[game.Id] = args[0];
var tracks = game.Tracks.SelectMany(t => new[] { t, t.Alt }).OfType<TrackDef>().ToArray();
OpusMemorySource Open(TrackDef track, OpusDecoderMode mode)
{
    AppSettings.Current.Playback.OpusDecoder = mode;
    return (OpusMemorySource)AudioSourceFactory.Create(game, track);
}

static void Check(bool ok, string message)
{
    if (!ok) throw new InvalidDataException(message);
}

using (var auto = Open(tracks[0], Auto))
{
    Console.WriteLine($"Auto: {auto.DecoderName}");
    if (args.Contains("--fallback"))
    {
        Check(auto.DecoderName.StartsWith("Concentus"), "未回退到托管解码");
        if (RuntimeInformation.ProcessArchitecture == Architecture.X64)
        {
            try
            {
                using var unexpected = Open(tracks[0], Native);
                throw new InvalidDataException("原生模式意外成功");
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("libopus"))
            {
                Console.WriteLine($"Native: {ex.Message}");
            }
        }
        return 0;
    }
    Check(auto.DecoderName.StartsWith("libopus"), "自动模式未使用 libopus");
}

// 用最大文件预热单槽 PCM 池，比较前将第一份结果复制出来并归还音源。
// 两条路径都能复用缓冲，计时仅含文件读取和音源构造。
var largest = tracks.MaxBy(t => new FileInfo(Path.Combine(args[0], "data", t.File!)).Length)!;
foreach (var mode in new[] { Managed, Native })
{
    using var warm = Open(largest, mode);
    Console.WriteLine($"{mode}: {warm.DecoderName}");
    Check(warm.DecoderName.StartsWith(mode == Managed ? "Concentus" : "libopus"), "解码器不符");
}
var stats = new List<(OpusDecoderMode Mode, double Ms, long Bytes)>();
OpusMemorySource Measure(TrackDef track, OpusDecoderMode mode)
{
    long before = GC.GetAllocatedBytesForCurrentThread();
    long start = Stopwatch.GetTimestamp();
    var source = Open(track, mode);
    stats.Add((mode, Stopwatch.GetElapsedTime(start).TotalMilliseconds,
        GC.GetAllocatedBytesForCurrentThread() - before));
    return source;
}

long count = 0, squares = 0, over100 = 0;
long peakFrame = 0;
int peak = 0;
string? peakFile = null;
byte[] a = [], b = new byte[65536];
for (int i = 0; i < tracks.Length; i++)
{
    var track = tracks[i];
    long total, intro;
    using (var first = Measure(track, i % 2 == 0 ? Native : Managed))
    {
        total = first.TotalBytes;
        intro = first.IntroBytes;
        if (a.Length < total) a = new byte[total];
        Check(first.Read(a, 0, (int)total) == total, "PCM 短读");
    }
    using var second = Measure(track, i % 2 == 0 ? Managed : Native);
    Check(total == second.TotalBytes && intro == second.IntroBytes, $"循环点不一致 {track.File}");
    int n, pos = 0;
    while ((n = second.Read(b, 0, b.Length)) > 0)
    {
        var x = MemoryMarshal.Cast<byte, short>(a.AsSpan(pos, n));
        pos += n;
        var y = MemoryMarshal.Cast<byte, short>(b.AsSpan(0, n));
        for (int k = 0; k < x.Length; k++)
        {
            int diff = Math.Abs(x[k] - y[k]);
            if (diff > 100) over100++;
            if (diff > peak)
            {
                peak = diff;
                peakFile = track.File;
                peakFrame = (pos - n) / 4 + k / 2;
            }
            squares += (long)diff * diff;
        }
        count += x.Length;
    }
    Check(pos == total, "PCM 长度不一致");
}

static void CheckLoop(OpusMemorySource source, string? file)
{
    var a = new byte[512];
    source.Seek(source.TotalBytes - 256);
    Check(source.Read(a, 0, 256) == 256, "曲末读取失败");
    source.Seek(source.IntroBytes);
    Check(source.Read(a, 256, 256) == 256, "循环点读取失败");
    var loop = new LoopSampleProvider(source, new PlaybackSettings());
    loop.SeekToFrame(source.TotalBytes / 4 - 64);
    var block = new float[256];
    Check(loop.Read(block) == block.Length, "循环点短读");
    for (int k = 0; k < block.Length; k++)
        Check(block[k] == BitConverter.ToInt16(a, k * 2) / 32768f, $"循环错位 {file}");
}
foreach (var group in stats.GroupBy(s => s.Mode))
{
    var times = group.Select(s => s.Ms).Order().ToArray();
    Console.WriteLine($"{group.Key} n={times.Length} avg={times.Average():F1} ms " +
        $"p50={times[times.Length/2]:F1} p95={times[(int)(times.Length*0.95)]:F1} ms " +
        $"managed alloc={group.Average(s => s.Bytes)/1048576:F2} MiB/track");
}
Console.WriteLine($"PCM samples={count}, RMS diff={Math.Sqrt((double)squares/count):F3}, " +
    $"peak={peak} ({peakFile} at {peakFrame/48000d:F3}s), >100={over100}");

int switches = 0;
foreach (var t in game.Tracks)
{
    using var main = Open(t, Auto);
    CheckLoop(main, t.File);
    if (t.Alt is null) continue;
    using var alt = Open(t.Alt, Auto);
    CheckLoop(alt, t.Alt.File);
    var from = new LoopSampleProvider(main, new PlaybackSettings());
    var to = new LoopSampleProvider(alt, new PlaybackSettings());
    var mixer = new CrossfadeMixer(WaveFormat.CreateIeeeFloatWaveFormat(44100, 2));
    var block = new float[4410];
    from.SeekToFrame(480000);
    mixer.SwitchTo(new WdlResamplingSampleProvider(from, 44100), TimeSpan.Zero);
    mixer.Read(block);
    bool aligned = false;
    mixer.SwitchTo(new WdlResamplingSampleProvider(to, 44100), PlayerEngine.AltCrossfade, () =>
    {
        to.SeekToTime(from.CurrentTime);
        aligned = Math.Abs((to.CurrentTime - from.CurrentTime).TotalSeconds) <= 1.1 / 48000;
    });
    Check(mixer.Read(block) == block.Length && aligned && block.All(float.IsFinite), $"切换失败 {t.File}");
    switches++;
}
Console.WriteLine($"Passed: {tracks.Length} loop checks, {switches} crossfades");

// 模拟预读与播放并行打开同一首歌，检查两份完整 PCM，不依赖声卡或时序阈值。
AppSettings.Current.Playback.OpusDecoder = Auto;
var t0 = game.Tracks[0];
var pending = Task.Run(() => AudioSourceFactory.Create(game, t0));
using var foreground = AudioSourceFactory.Create(game, t0);
using var background = pending.GetAwaiter().GetResult();
int read;
while ((read = foreground.Read(a, 0, b.Length)) > 0)
    Check(background.Read(b, 0, read) == read && a.AsSpan(0, read).SequenceEqual(b.AsSpan(0, read)),
          "并发解码内容不一致");
Check(background.PositionBytes == background.TotalBytes, "并发解码长度不一致");

// 容器损坏应明确报错，不能触发解码器回退并掩盖错误。
foreach (var mode in new[] { Auto, Native, Managed })
{
    try
    {
        using var bad = new OpusMemorySource(new byte[40 + 488], null, null, mode);
        throw new Exception("错误的包长被接受");
    }
    catch (InvalidDataException ex) when (ex.Message.Contains("包长")) { }
}
Console.WriteLine("Passed: concurrent decoding and malformed record checks");
return 0;
