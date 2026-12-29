using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jarvis.Core;
using Jarvis.Core.Mind;
using Jarvis.Core.Store;
using Jarvis.Core.Wire;
using Jarvis.Hands;
using Jarvis.Service;
using Jarvis.Voice;

namespace Jarvis.Tests;

public sealed class UpgradeTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "jarvis-upg-" + Guid.NewGuid().ToString("n"));
    readonly Kernel k;

    public UpgradeTests()
    {
        k = new Kernel(_dir, minds: x => [x.Cloud]);
    }

    public void Dispose()
    {
        k.Dispose();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [Fact]
    public void FreeAI_and_NVIDIA_providers_are_configured_with_correct_urls_and_models()
    {
        var freeai = Provider.Of("freeai");
        Assert.NotNull(freeai);
        Assert.Equal("https://www.freeai.com/api/v1", freeai!.Base);
        Assert.Equal("auto/chat:free", k.Cloud.Model(freeai));

        var nvidia = Provider.Of("nvidia");
        Assert.NotNull(nvidia);
        Assert.Equal("https://integrate.api.nvidia.com/v1", nvidia!.Base);
        Assert.Equal("meta/llama-3.3-70b-instruct", k.Cloud.Model(nvidia));

        var (freeModels, freeBest) = CloudMind.Pick("freeai", """{"data":[{"id":"auto/coding:free"},{"id":"auto/chat:free"},{"id":"llama-3-embed"}]}""");
        Assert.Equal("auto/chat:free", freeBest);
        Assert.DoesNotContain(freeModels, m => m.Contains("embed"));

        var (nvModels, nvBest) = CloudMind.Pick("nvidia", """{"data":[{"id":"nvidia/nv-embedqa-e5-v5"},{"id":"meta/llama-3.3-70b-instruct"},{"id":"qwen/qwen2.5-72b-instruct"}]}""");
        Assert.Equal("meta/llama-3.3-70b-instruct", nvBest);
        Assert.DoesNotContain(nvModels, m => m.Contains("embed"));
    }

    [Fact]
    public void Jarvis_rename_and_pipe_names_are_consistent()
    {
        Assert.Equal("jarvis-core", Peer.Name);
        Assert.EndsWith("jarvis.db", k.Db.GetType().Name == "Db" ? Path.Combine(_dir, "jarvis.db") : "");
        Assert.True(File.Exists(Path.Combine(_dir, "jarvis.db")));
    }

    [Theory]
    [InlineData("Hello Jarvis", true)]
    [InlineData("Hey Jarvis, open YouTube", true)]
    [InlineData("Jarvis", true)]
    [InlineData("जार्विस सुनो", true)]
    [InlineData("hello world", false)]
    public void Wake_word_recognises_Hello_Jarvis_and_Jarvis(string heard, bool expected)
    {
        Assert.Equal(expected, Conversation.Called(heard));
    }

    [Fact]
    public void Ears_fallback_VAD_works_even_without_silero_onnx()
    {
        using var ears = new Ears(false);
        var silence = new float[Mic.Frame];
        var loud = new float[Mic.Frame];
        for (int i = 0; i < loud.Length; i++) loud[i] = 0.25f * MathF.Sin(2 * MathF.PI * 300f * i / Mic.Rate);

        var detect = typeof(Ears).GetMethod("DetectSpeechFallback", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        Assert.False((bool)detect.Invoke(ears, [silence])!);
        Assert.True((bool)detect.Invoke(ears, [loud])!);

        // Feed frames through Ears.Hear to confirm no exceptions regardless of whether silero_vad.onnx is loaded
        ears.Hear(loud);
        ears.Hear(silence);
    }

    [Theory]
    [InlineData("15 min", 900)]
    [InlineData("15 minutes", 900)]
    [InlineData("15:00", 900)]
    [InlineData("1:30:00", 5400)]
    [InlineData("900", 900)]
    [InlineData("1 hour 5 min", 3900)]
    public void BrowserControl_parses_timestamps_accurately(string raw, int expectedSeconds)
    {
        Assert.Equal(expectedSeconds, BrowserControl.ParseSeconds(raw));
    }

    [Theory]
    [InlineData("open edge and open youtube", "browser.open")]
    [InlineData("edge kholke fir youtube kholo", "browser.open")]
    [InlineData("open youtube in edge", "browser.open")]
    [InlineData("seek to 15 minutes", "youtube.seek")]
    [InlineData("video ko 15 min pe leke jao", "youtube.seek")]
    [InlineData("seek to 15:00", "youtube.seek")]
    public void Router_understands_browser_and_youtube_seek_commands(string text, string expectedIntent)
    {
        var intent = Router.Read(text);
        Assert.NotNull(intent);
        Assert.Equal(expectedIntent, intent!.Name);
    }

    [Fact]
    public void Tools_include_browser_youtube_vision_click_keys_and_window_controls()
    {
        var tools = Tools.For(k, k.Assistant, "test", "en", new Run(), (_, _) => { }, _ => { });
        var names = tools.Select(t => t.Name).ToHashSet();
        Assert.Contains("browser_open", names);
        Assert.Contains("youtube_control", names);
        Assert.Contains("vision_look", names);
        Assert.Contains("click_at", names);
        Assert.Contains("keys_press", names);
        Assert.Contains("wait_seconds", names);
        Assert.Contains("window_list", names);
    }

    [Fact]
    public void Whisper_tidy_fixes_jarvis_variants()
    {
        Assert.Equal("Jarvis open Edge", Whisper.Tidy("Jarvas open Edge"));
        Assert.Equal("Hello Jarvis", Whisper.Tidy("Hello जार्विस"));
    }

    [Fact]
    public async Task Woke_during_speaking_interrupts_immediately_even_after_two_seconds()
    {
        var mic = new FakeMic();
        var spk = new FakeSpeaker();
        using var conv = new Conversation(k, mic, spk);
        k.Settings.Set("voice.wake", "true", Origin.Owner);
        conv.Arm();

        // Simulate JARVIS speaking for > 3 seconds
        var t = typeof(Conversation);
        var fState = t.GetProperty("State")!;
        fState.SetValue(conv, Talk.Speaking);
        t.GetField("_speechAt", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(conv, DateTime.UtcNow.AddSeconds(-5));

        t.GetMethod("Woke", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .Invoke(conv, null);

        await Task.Delay(50);
        Assert.Equal(Talk.Listening, conv.State);
        Assert.True(spk.Cuts > 0);
    }

    [Fact]
    public async Task CloudMind_See_sends_multimodal_image_url_payload()
    {
        using var web = new HttpListener();
        var tcp = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();
        web.Prefixes.Add($"http://127.0.0.1:{port}/");
        web.Start();

        string? bodyGot = null;
        _ = Task.Run(async () =>
        {
            var ctx = await web.GetContextAsync();
            bodyGot = await new StreamReader(ctx.Request.InputStream, Encoding.UTF8).ReadToEndAsync();
            var resp = Encoding.UTF8.GetBytes(Json.Write(new { choices = new[] { new { message = new { content = "Dice at [500, 820]" } } }, usage = new { prompt_tokens = 10, completion_tokens = 5 } }));
            ctx.Response.ContentType = "application/json";
            await ctx.Response.OutputStream.WriteAsync(resp);
            ctx.Response.Close();
        });

        k.Settings.Set("cloud.provider", "custom", Origin.Owner);
        k.Settings.Set("cloud.url", $"http://127.0.0.1:{port}/v1", Origin.Owner);
        k.Settings.Set("cloud.model.custom", "vision-test", Origin.Owner);
        k.Settings.Set("mind.cloud", "true", Origin.Owner);

        var png = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 };
        var res = await k.Cortex.See(png, "Find the dice", false, default);
        Assert.Contains("[500, 820]", res);
        Assert.NotNull(bodyGot);
        Assert.Contains("image_url", bodyGot!);
        Assert.Contains("data:image/png;base64,", bodyGot!);
    }

    [Fact]
    public async Task Double_wake_does_not_toggle_listening_off()
    {
        var mic = new FakeMic();
        var spk = new FakeSpeaker();
        using var conv = new Conversation(k, mic, spk);
        k.Settings.Set("voice.wake", "true", Origin.Owner);
        conv.Arm();
        await Task.Delay(50);

        var t = typeof(Conversation);
        var woke = t.GetMethod("Woke", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        woke.Invoke(conv, null);
        await Task.Delay(120);
        Assert.Equal(Talk.Listening, conv.State);

        // Calling internal ListenInternal(toggle: false) again while Listening must stay Listening
        var listenInternal = t.GetMethod("ListenInternal", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        await (Task)listenInternal.Invoke(conv, [false])!;
        Assert.Equal(Talk.Listening, conv.State);
    }

    [Fact]
    public async Task Command_spoken_after_wake_is_not_dropped()
    {
        var mic = new FakeMic();
        var spk = new FakeSpeaker();
        using var conv = new Conversation(k, mic, spk);
        k.Settings.Set("voice.wake", "true", Origin.Owner);
        conv.Arm();
        await Task.Delay(50);

        var t = typeof(Conversation);
        t.GetMethod("Woke", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(conv, null);
        await Task.Delay(120);
        Assert.Equal(Talk.Listening, conv.State);

        // Even if the utterance is just "help" without repeating "Jarvis", Turn must NOT drop it back to Rest/Waiting
        var turn = t.GetMethod("Turn", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var heard = new Heard("what can you do", "en", 0);
        var turnTask = (Task)turn.Invoke(conv, [new float[160], Task.FromResult(heard)])!;
        for (int i = 0; i < 200 && !turnTask.IsCompleted; i++) { if (spk.Samples > 0) spk.Finish(); await Task.Delay(25); }
        await turnTask;
        Assert.Equal(Talk.Listening, conv.State);
        Assert.True(spk.Samples > 0);
    }

    [Fact]
    public void IsSelfEcho_identifies_speaker_bleed_but_allows_interrupt_phrases()
    {
        Assert.True(Conversation.IsSelfEcho("Good morning sir how can I help", "Good morning sir, how can I help you today?"));
        Assert.False(Conversation.IsSelfEcho("Jarvis stop speaking", "Here is the weather forecast for today"));
        Assert.False(Conversation.IsSelfEcho("open YouTube in Edge", "Here is the weather forecast for today"));
    }

    [Fact]
    public void EdgeVoice_is_natively_available_without_python_bridge()
    {
        var edge = new EdgeVoice(k.Settings, bridge: null);
        Assert.True(edge.Available);
        var tok = EdgeTtsNative.GenerateGecV2(1700000000.0);
        Assert.Equal("2CD23A2CA0B2595A-F3C846C370E05F9CC83ACC5F995C5F5D87A4D0F14CE8936A0F902E64099E38A2", tok);
    }

    [Fact]
    public async Task Native_EdgeTts_synthesizes_and_decodes_24khz_pcm_in_csharp()
    {
        var pcm = await EdgeTtsNative.SynthesizePcm("Hello sir, native Edge TTS is online.", "en-GB-RyanNeural", "+0%", default);
        Assert.True(pcm.Length > 10000, $"Expected > 10000 PCM samples at 24kHz, got {pcm.Length}");
        Assert.Contains(pcm, s => MathF.Abs(s) > 0.05f);
    }

    [Fact]
    public async Task Superseding_Answer_cancels_previous_speech_instead_of_queuing()
    {
        var mic = new FakeMic();
        var spk = new FakeSpeaker();
        using var conv = new Conversation(k, mic, spk);
        var answer = typeof(Conversation).GetMethod("Answer", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

        // First slow speech starts playing; superseding second speech must cut it immediately rather than piling up
        var first = (Task)answer.Invoke(conv, ["First sentence that should be cut off when superseded.", "en", null, false])!;
        for (int i = 0; i < 80 && spk.Samples == 0; i++) await Task.Delay(50);
        Assert.True(spk.Samples > 0);

        var second = (Task)answer.Invoke(conv, ["Second clean complete sentence.", "en", null, true])!;
        for (int i = 0; i < 120 && !second.IsCompleted; i++) { spk.Finish(); await Task.Delay(30); }
        await first;
        await second;
        Assert.True(spk.Cuts > 0);
    }

    [Theory]
    [InlineData("close all tab except this one", "op_others", null)]
    [InlineData("close all tabs except this one", "op_others", null)]
    [InlineData("close other tabs", "op_others", null)]
    [InlineData("is tab ko chhodke baaki sab tabs band karo", "op_others", null)]
    [InlineData("switch to youtube tab", "op_switch", "youtube")]
    [InlineData("reopen closed tab", "op_reopen", null)]
    [InlineData("list open tabs", "op_list", null)]
    [InlineData("close the github tab", "op_close", "github")]
    public void Router_understands_close_other_tabs_and_browser_tab_commands(string phrase, string expectedGroup, string? expectedTarget)
    {
        var intent = Router.Read(phrase);
        Assert.NotNull(intent);
        Assert.Equal("browser.tabs", intent!.Name);
        Assert.NotNull(intent[expectedGroup]);
        if (expectedTarget != null) Assert.Equal(expectedTarget, intent["target"]);
    }

    [Fact]
    public void Tools_include_browser_tabs_tool()
    {
        var tools = Tools.For(k, k.Assistant, "test", "en", new Run(), (_, _) => { }, _ => { });
        Assert.Contains(tools, t => t.Name == "browser_tabs");
        Assert.True(Tools.Acts("browser_tabs"));
    }

    [Fact]
    public void Ended_while_thinking_does_not_interrupt_or_spawn_duplicate_turn()
    {
        var mic = new FakeMic();
        var spk = new FakeSpeaker();
        using var conv = new Conversation(k, mic, spk);
        var t = typeof(Conversation);
        t.GetProperty("State")!.SetValue(conv, Talk.Thinking);
        t.GetField("_busy", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(conv, true);

        t.GetMethod("Began", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(conv, null);
        t.GetMethod("Ended", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(conv, [new float[1600]]);

        Assert.Equal(Talk.Thinking, conv.State);
    }

    [Fact]
    public void Owner_ordered_controls_do_not_require_repeated_approvals_while_grave_actions_still_do()
    {
        Assert.True(Onscreen.AllowByCommand("play the first video", "Official Trailer", "button"));
        Assert.True(Onscreen.AllowByCommand("click Download", "Download", "button"));
        Assert.True(Onscreen.AllowByCommand("Ludo khelo apna turn chalo", "Roll Dice", "button"));
        Assert.False(Onscreen.AllowByCommand("get this ready to go out whenever", "Publish", "button"));
        Assert.False(Onscreen.AllowByCommand("click Publish", "Publish", "button"));

        k.Settings.Set("autonomy", "autonomous", Origin.Owner);
        var d = k.Guardian.Evaluate(new("input.act", new { app = "msedge" }, Origin.Model, "spoken", "Click", Tainted: false, Named: false));
        Assert.Equal(Jarvis.Core.Guardian.Verdict.Allow, d.Verdict);
    }

    [Fact]
    public async Task NocaGrid_maps_points_crops_subgrid_and_detects_visual_diff()
    {
        // 0..1000 boundary mapping never overshoots outside [0, width-1]
        var (px0, py0) = NocaGrid.GridPoint(1920, 1080, 0, 0);
        var (pxMax, pyMax) = NocaGrid.GridPoint(1920, 1080, 1000, 1000);
        Assert.Equal((0, 0), (px0, py0));
        Assert.Equal((1919, 1079), (pxMax, pyMax));

        // Annotate synthetic 400x300 dark BGRA frame with 0..1000 grid + cursor reticle
        var bgra = new byte[400 * 300 * 4];
        var sigA = NocaGrid.ComputeSignature(bgra, 400, 300);
        var bgraB = new byte[400 * 300 * 4];
        Array.Fill(bgraB, (byte)200);
        Assert.Equal(0.0, NocaGrid.DiffPercent(sigA, NocaGrid.ComputeSignature(bgra, 400, 300)));
        Assert.Equal(100.0, NocaGrid.DiffPercent(sigA, NocaGrid.ComputeSignature(bgraB, 400, 300)));

        NocaGrid.AnnotateBgra(bgra, 400, 300, 500, 500);
        Assert.Contains(bgra, b => b > 100); // Grid/rulers/cursor pixels drawn

        // Encode raw -> crop [200, 400] (+200x200) -> verify sub-grid PNG & global coordinate back-mapping
        var rawBgra = new byte[400 * 300 * 4];
        var rawPng = await NocaGrid.EncodeBgraToPngAsync(rawBgra, 400, 300);
        var crop = await NocaGrid.CropAnnotatedPngAsync(rawPng, 200, 400, 200, 200, 512);
        Assert.True(crop.ZoomGridPng.Length > 100);
        var (origX, origY) = NocaGrid.MapBack(crop.OriginX, crop.OriginY, crop.ScaleX, crop.ScaleY, 500, 500);
        Assert.InRange(origX, 298, 302);
        Assert.InRange(origY, 498, 502);
    }

    [Fact]
    public void Tools_include_noca_computer_use_primitives_and_conditional_bridge()
    {
        var toolsWithoutNoca = Tools.For(k, k.Assistant, "test", "en", new Run(), (_, _) => { }, _ => { });
        Assert.Contains(toolsWithoutNoca, t => t.Name == "zoom_look");
        Assert.Contains(toolsWithoutNoca, t => t.Name == "drag_at");
        Assert.Contains(toolsWithoutNoca, t => t.Name == "hover_at");
        Assert.Contains(toolsWithoutNoca, t => t.Name == "scroll_at");
        Assert.DoesNotContain(toolsWithoutNoca, t => t.Name == "noca_task");

        k.Settings.Set("noca.command", "wsl noca", Origin.Owner);
        var toolsWithNoca = Tools.For(k, k.Assistant, "test", "en", new Run(), (_, _) => { }, _ => { });
        Assert.Contains(toolsWithNoca, t => t.Name == "noca_task");
        var split = NocaBridge.SplitCommand("wsl noca --profile fast");
        Assert.Equal("wsl", split.Exe);
        Assert.Equal(["noca", "--profile", "fast"], split.Args);
    }
}
