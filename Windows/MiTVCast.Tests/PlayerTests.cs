using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Web.Script.Serialization;

namespace MiTVCast.Tests;

internal static class PlayerTests
{
    private static Uri Load(string json, string moviePath, int duration, int? offset, string? mediaId = null,
        string? requestId = null, bool subtitleMkv = false)
    {
        var message = new TVMessage(json);
        var values = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
        if (values.Count != 6 + (mediaId == null ? 0 : 1) + (requestId == null ? 0 : 1) ||
            message.Text("mediaId") != mediaId || message.Text("requestId") != requestId ||
            message.Operation != "load" || message.Text("title") != Path.GetFileNameWithoutExtension(moviePath) ||
            values["live"] is not bool live || live != offset.HasValue || message.Number("duration") != duration ||
            message.Number("offset") != (offset ?? 0) || !Uri.TryCreate(message.Text("url"), UriKind.Absolute, out var url))
            throw new Exception("Invalid MiTVCast TV load fields");

        // LanServer.kt accepts only a literal sender address, port and /UUID/video.ext.
        string extension = live ? subtitleMkv ? ".mkv" : ".ts" : Path.GetExtension(moviePath).ToLowerInvariant();
        if (url.Scheme != "http" || url.Authority != $"{IPAddress.Loopback}:{url.Port}" || url.UserInfo != "" ||
            url.Query != "" || url.Fragment != "" || url.Segments.Length != 3 ||
            !Guid.TryParseExact(url.Segments[1].TrimEnd('/'), "D", out _) || url.Segments[2] != "video" + extension)
            throw new Exception("Invalid MiTVCast TV media URL");
        return url;
    }

    private static async Task TestResumeAsync(SocketTV tv, string moviePath, Action<bool, string> check)
    {
        string mediaId;
        using (var file = VideoServer.Open(moviePath)) mediaId = LibraryEntry.MediaId(file);
        check(mediaId.Length == 64 && mediaId.All(c => "0123456789abcdef".Contains(c)), "opaque media ID");
        using (var direct = new Playback(tv.Target, moviePath, 60, null))
        {
            var accept = tv.AcceptAsync(tv.MultiGreeting);
            await direct.StartAsync();
            using var peer = await accept;
            var url = Load(await peer.ReadAsync(), moviePath, 60, null, mediaId);
            await peer.SendAsync(new { op = "state", state = "PLAYING", url = url.AbsoluteUri, elapsed = 17, duration = 60 });
            await peer.SynchronizeAsync();
            await direct.PollAsync();
            check(direct.Elapsed == 17, "direct loads carry media ID and use receiver-side resume without a query");
        }
        using (var live = new Playback(tv.Target, moviePath, 60, 0))
        {
            var accept = tv.AcceptAsync(tv.MultiGreeting);
            var start = live.StartAsync();
            using var peer = await accept;
            var query = new TVMessage(await peer.ReadAsync());
            check(query.Operation == "resume" && query.Text("mediaId") == mediaId, "query before the first live load");
            await peer.SendAsync(new { op = "state", state = "STOPPED", url = "", elapsed = 0, duration = 0 });
            await peer.SendAsync(new { op = "heartbeat" });
            await peer.SendAsync(new { op = "resume", mediaId, seconds = 17 });
            await start;
            var url = Load(await peer.ReadAsync(), moviePath, 43, 17, mediaId);
            check(live.Elapsed == 17 && live.Duration == 60, "live offset preserves full timeline");
            await peer.SendAsync(new { op = "state", state = "PLAYING", url = url.AbsoluteUri, elapsed = 3, duration = 43 });
            await peer.SynchronizeAsync();
            await live.PollAsync();
            check(live.Elapsed == 20 && live.Duration == 60, "live playback clock adds resume offset once");
            await live.SeekAsync(0);
            var restart = Load(await peer.ReadAsync(), moviePath, 60, 0, mediaId);
            check(live.Elapsed == 0 && restart != url, "explicit restart skips resume lookup");
            await live.SeekAsync(11);
            var next = Load(await peer.ReadAsync(), moviePath, 49, 11, mediaId);
            check(live.Elapsed == 11 && next != restart, "explicit seek keeps identity without another query");
        }
        foreach (var seconds in new[] { 0, 604800 })
        {
            using var live = new Playback(tv.Target, moviePath, 0, 0);
            var accept = tv.AcceptAsync(tv.ResumeGreeting);
            var start = live.StartAsync();
            using var peer = await accept;
            await peer.ReadAsync();
            await peer.SendAsync(new { op = "resume", mediaId, seconds });
            await start;
            Load(await peer.ReadAsync(), moviePath, 0, seconds, mediaId);
            check(live.Elapsed == seconds, "resume boundaries with unknown duration");
        }
        foreach (var reply in new[] { new { mediaId = new string('0', 64), seconds = 3 },
            new { mediaId, seconds = -1 }, new { mediaId, seconds = 604801 } })
        {
            using var live = new Playback(tv.Target, moviePath, 60, 0);
            var accept = tv.AcceptAsync(tv.ResumeGreeting);
            var start = live.StartAsync();
            using var peer = await accept;
            await peer.ReadAsync();
            await peer.SendAsync(new { op = "resume", reply.mediaId, reply.seconds });
            bool invalid = false;
            try { await start; }
            catch (IOException ex) when (ex.Message.Contains("无效的播放进度")) { invalid = true; }
            check(invalid && live.Bytes == 0, "reject invalid or mismatched resume response before streaming");
        }
        using (var live = new Playback(tv.Target, moviePath, 60, 0))
        {
            var accept = tv.AcceptAsync(tv.ResumeGreeting);
            var start = live.StartAsync();
            using var peer = await accept;
            await peer.ReadAsync();
            bool timedOut = false;
            if (await Task.WhenAny(start, Task.Delay(9000)) == start)
            {
                try { await start; }
                catch (IOException ex) when (ex.Message.Contains("超时")) { timedOut = true; }
            }
            check(timedOut && live.Bytes == 0, "silent TV cannot block a resume query indefinitely");
        }
    }

    private static async Task TestRequestIdAsync(SocketTV tv, string path, Action<bool, string> check)
    {
        foreach (bool multiple in new[] { false, true })
        {
            var requestId = Guid.NewGuid().ToString("D");
            using var client = new ReceiverClient(tv.Target, requestId);
            using var first = new VideoServer(path, tv.Target, 5);
            var accept = tv.AcceptAsync(multiple ? tv.MultiGreeting : tv.ResumeGreeting);
            await client.CastAsync(first, 55, CancellationToken.None);
            using var peer = await accept;
            var initial = Load(await peer.ReadAsync(), path, 55, 5, first.MediaId, multiple ? requestId : null);
            using var restart = new VideoServer(path, tv.Target, 0);
            await client.CastAsync(restart, 60, CancellationToken.None);
            var next = Load(await peer.ReadAsync(), path, 60, 0, first.MediaId);
            using var seek = new VideoServer(path, tv.Target, 8);
            await client.CastAsync(seek, 52, CancellationToken.None);
            var last = Load(await peer.ReadAsync(), path, 52, 8, first.MediaId);
            check(initial != next && next != last, "request ID only on initial load with a capable player");
        }
    }

    private static void Fixture(string args)
    {
        string helper = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ffmpeg.exe");
        using var process = Process.Start(new ProcessStartInfo(helper, "-nostdin -v error -y " + args)
        {
            UseShellExecute = false, CreateNoWindow = true
        }) ?? throw new IOException("Cannot start FFmpeg");
        if (!process.WaitForExit(10000)) { process.Kill(); throw new TimeoutException("FFmpeg TV fixture"); }
        if (process.ExitCode != 0) throw new IOException("Invalid FFmpeg TV fixture");
    }

    private static async Task TestSubtitlesAsync(SocketTV tv, string plain, Action<bool, string> check)
    {
        // The packaged AC-3 fixture contains silent audio and has keyframes every second.
        var folder = Path.GetDirectoryName(plain)!;
        var source = Path.Combine(folder, "tv-captions.mp4");
        var en = Path.Combine(folder, "tv-en.srt");
        var zh = Path.Combine(folder, "tv-zh.srt");
        File.WriteAllText(en, "1\n00:00:19,500 --> 00:00:20,500\nEnglish\n", Encoding.UTF8);
        File.WriteAllText(zh, "1\n00:00:01,000 --> 00:00:02,000\n开始\n\n" +
            "2\n00:00:19,500 --> 00:00:20,500\n测试字幕\n", Encoding.UTF8);
        Fixture($"-i \"{plain}\" -i \"{en}\" -i \"{zh}\" -map 0:v -map 0:a -map 1:s -map 2:s " +
            "-c copy -c:s mov_text -metadata:s:s:0 language=eng -disposition:s:0 default " +
            $"-metadata:s:s:1 language=chi -disposition:s:1 0 \"{source}\"");
        var preview = MediaTools.Inspect(source, default, metadataOnly: true);
        check(preview.Recommended && preview.SubtitleStream == 3, "TV selects Chinese text ahead of the English default");
        using (var stopped = new VideoServer(source, tv.Target, 0))
        {
            stopped.Dispose();
            bool cancelled = false;
            try { await stopped.StartLiveAsync(0, true, default); }
            catch (OperationCanceledException) { cancelled = true; }
            check(cancelled, "A stopped server cannot start a late subtitle stream");
        }
        string Hello(object capability, int resume = 0) => new JavaScriptSerializer().Serialize(new
        {
            op = "hello", version = 1, receiverID = tv.ID, subtitleMkv = capability, resume
        });
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
            { Timeout = TimeSpan.FromSeconds(10) };
        foreach (var (path, hello) in new[] { (plain, Hello(1)), (source, Hello("1")), (source, Hello(0)) })
        {
            using var ts = new Playback(tv.Target, path, 24, 18);
            var accept = tv.AcceptAsync(hello);
            await ts.StartAsync();
            using var peer = await accept;
            var url = Load(await peer.ReadAsync(), path, 6, 18);
            using var head = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, url));
            check(head.Content.Headers.ContentType.MediaType == "video/mp2t" && ts.Bytes == 0,
                "TV retains TS without a text track or explicit numeric Matroska support");
        }
        var output = Path.Combine(folder, "tv-converted.mkv");
        using (var live = new Playback(tv.Target, source, 24, 0))
        {
            var accept = tv.AcceptAsync(Hello(1, 1));
            var start = live.StartAsync();
            using var peer = await accept;
            var request = new TVMessage(await peer.ReadAsync());
            string id = request.Text("mediaId")!;
            await peer.SendAsync(new { op = "resume", mediaId = id, seconds = 18 });
            await start;
            var url = Load(await peer.ReadAsync(), source, 6, 18, id, subtitleMkv: true);
            using var response = await http.GetAsync(url);
            check(response.Content.Headers.ContentType.MediaType == "video/x-matroska" &&
                response.Headers.AcceptRanges.Contains("none") && live.Elapsed == 18,
                "Subtitle-capable TV resumes a live Matroska stream with the original media ID");
            File.WriteAllBytes(output, await response.Content.ReadAsByteArrayAsync());
            var cue = Path.Combine(folder, "tv-result.srt");
            Fixture($"-xerror -i \"{output}\" -map 0:s:0 -c:s copy \"{cue}\" -map 0:v:0 -map 0:a:0 -f null -");
            var result = SubtitleTrack.Parse(File.ReadAllText(cue));
            check(MediaTools.Inspect(output, default, metadataOnly: true).Codec == "AAC" &&
                result?.TextAt(TimeSpan.FromSeconds(2)) == "测试字幕" && result.TextAt(TimeSpan.FromSeconds(3)) == "",
                "Live MKV decodes with AAC and the selected SRT cue adjusted for the resume offset");
            await live.SeekAsync(0);
            var restart = Load(await peer.ReadAsync(), source, 24, 0, id, subtitleMkv: true);
            check(restart != url && live.Elapsed == 0, "Seeking keeps Matroska on the same playback socket");
            using var stream = await http.GetAsync(restart, HttpCompletionOption.ResponseHeadersRead);
            using var input = await stream.Content.ReadAsStreamAsync();
            check(await input.ReadAsync(new byte[1024], 0, 1024) > 0, "Live subtitle stream starts before a seek");
            await live.SeekAsync(18);
            var replacement = Load(await peer.ReadAsync(), source, 6, 18, id, subtitleMkv: true);
            var drain = input.CopyToAsync(Stream.Null);
            check(replacement != restart && await Task.WhenAny(drain, Task.Delay(3000)) == drain,
                "Seeking cancels the old subtitle stream while retaining its TV session");
            try { await drain; }
            catch (IOException) { /* Closing an active stream can reset the HTTP socket. */ }
        }
        using var direct = new Playback(tv.Target, output, 6, null);
        var connect = tv.AcceptAsync(Hello(1));
        await direct.StartAsync();
        using var socket = await connect;
        var raw = Load(await socket.ReadAsync(), output, 6, null);
        var original = File.ReadAllBytes(output);
        check(original.SequenceEqual(await http.GetByteArrayAsync(raw)), "Direct MKV retains the complete original file");
        using var range = new HttpRequestMessage(HttpMethod.Get, raw);
        range.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(10, 99);
        using var partial = await http.SendAsync(range);
        check(partial.StatusCode == HttpStatusCode.PartialContent &&
            original.Skip(10).Take(90).SequenceEqual(await partial.Content.ReadAsByteArrayAsync()),
            "Direct MKV keeps exact HTTP byte ranges with a subtitle-capable TV");
    }

    public static async Task RunAsync(string moviePath, Action<bool, string> check)
    {
        using var tv = new SocketTV();
        await TestResumeAsync(tv, moviePath, check);
        await TestRequestIdAsync(tv, moviePath, check);
        if (MediaTools.Available) await TestSubtitlesAsync(tv, moviePath, check);
        using (var player = new Playback(tv.Target, moviePath, 24, null))
        {
            var accept = tv.AcceptAsync();
            await player.StartAsync();
            using var peer = await accept;
            var url = Load(await peer.ReadAsync(), moviePath, 24, null);
            Task State(string state, string uri, int elapsed) => peer.SendAsync(new
            {
                op = "state", state, url = uri, elapsed, duration = 25, error = ""
            });
            await State("STOPPED", "", 0);
            await State("PLAYING", "previous", 17);
            await peer.SynchronizeAsync();
            await player.PollAsync();
            check(player.State == PlaybackState.Loading && player.Elapsed == 0 && player.Duration == 24,
                "TV ignores idle and previous-stream updates until the new URL is confirmed");
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
            {
                Timeout = TimeSpan.FromSeconds(8)
            };
            var data = await http.GetByteArrayAsync(url);
            check(File.ReadAllBytes(moviePath).SequenceEqual(data), "TV load URL uses Android-compatible UUID and serves exact video bytes");
            await State("PLAYING", url.AbsoluteUri, 4);
            await peer.SynchronizeAsync();
            await player.PollAsync();
            check(player.State == PlaybackState.Playing && player.Elapsed == 4 && player.Duration == 25,
                "TV pushed position and duration update Windows playback");
            await player.ToggleAsync();
            check(new TVMessage(await peer.ReadAsync()).Operation == "pause", "TV pause");
            await State("PAUSED_PLAYBACK", url.AbsoluteUri, 5);
            await peer.SynchronizeAsync();
            await player.PollAsync();
            check(player.State == PlaybackState.Paused && player.Elapsed == 5, "TV pushed paused state");
            await player.ToggleAsync();
            await player.SeekAsync(14);
            var play = new TVMessage(await peer.ReadAsync());
            var seek = new TVMessage(await peer.ReadAsync());
            check(play.Operation == "play" && seek.Operation == "seek" && seek.Number("seconds") == 14,
                "TV resume and absolute seek on the original socket");
            await player.StopAsync();
            var stop = new TVMessage(await peer.ReadAsync());
            await State("STOPPED", "", 0);
            await peer.SynchronizeAsync();
            await player.PollAsync();
            check(stop.Operation == "stop" && player.State == PlaybackState.Finished, "TV stop and end of playback");
        }

        // Only inspect the load commands. No encoder is started without a GET.
        using (var live = new Playback(tv.Target, moviePath, 60, 5))
        {
            var accept = tv.AcceptAsync();
            await live.StartAsync();
            using var peer = await accept;
            var old = Load(await peer.ReadAsync(), moviePath, 55, 5);
            await live.SeekAsync(24);
            var next = Load(await peer.ReadAsync(), moviePath, 36, 24);
            check(old != next && live.Elapsed == 24, "TV live seek rotates URL on one socket and sends remaining duration");
            await peer.SendAsync(new { op = "state", state = "ERROR", url = next.AbsoluteUri, elapsed = 0, duration = 36, error = "解码失败" });
            bool failed = false;
            for (int i = 0; i < 100 && !failed; i++)
            {
                try { await live.PollAsync(); }
                catch (IOException ex) when (ex.Message.Contains("解码失败")) { failed = true; }
                if (!failed) await Task.Delay(20);
            }
            check(failed, "TV playback errors reach the Windows player");
        }

        using (var server = new VideoServer(moviePath, tv.Target))
        using (var client = new ReceiverClient(tv.Target))
        {
            var accept = tv.AcceptAsync("{\"op\":\"hello\",\"version\":2}");
            bool refused = false;
            try { await client.CastAsync(server, 24, CancellationToken.None); }
            catch (IOException ex) when (ex.Message.Contains("协议不兼容")) { refused = true; }
            using var peer = await accept;
            bool closed = false;
            try { await peer.ReadAsync(); }
            catch (IOException) { closed = true; }
            check(refused && closed, "incompatible TV receives no video URL");
        }
    }
}
