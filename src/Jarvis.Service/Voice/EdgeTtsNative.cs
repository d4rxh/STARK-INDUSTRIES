using System.Buffers.Binary;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jarvis.Voice;

/// <summary>
/// Built-in native C# client for Microsoft Edge Neural TTS + Windows Media Foundation MP3-to-PCM decoding.
/// Requires zero Python processes or external binaries.
/// </summary>
public static class EdgeTtsNative
{
    const string TrustedClientToken = "6A5AA1D4EAFF4E9FB37E23D68491D6F4";
    const string SecMsGecVersion = "2-143.0.3650.75";
    const string WssBase = "wss://speech.platform.bing.com/consumer/speech/synthesize/readaloud/edge/v1";
    const string EdgeOrigin = "chrome-extension://jdiccldimpdaibmpdkjnbmckianbfold";
    const string EdgeUa = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/143.0.0.0 Safari/537.36 Edg/143.0.0.0";

    static double _clockSkewSeconds;
    static readonly Lock _skewGate = new();
    static readonly Guid MfSourceReaderFirstAudioStream = unchecked((Guid)new(0xFFFFFFFD, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0));

    // ---- Edge DRM v2 Sec-MS-GEC token ----

    static readonly uint[] ShaInit = [0x6A09E667u, 0xBB67AE85u, 0x3C6EF372u, 0xA54FF53Au, 0x510E527Fu, 0x9B05688Cu, 0x1F83D9ABu, 0x5BE0CD19u];
    static readonly uint[] ShaState = [0xFD9FBEA2u, 0x91243CE7u, 0xBE499094u, 0xCD2E1E0Au, 0x6C006F49u, 0x04BD35ABu, 0xFEB0A7E4u, 0x03EFFBD2u];
    static readonly uint[] ShaSched = [0xEB24BF9Eu, 0x1558691Fu, 0xA0C09EE2u, 0x0CFA32BAu, 0xA622EE8Cu, 0xD1DD9491u, 0xC0DD25A0u, 0xF9E70AB6u, 0xF0C31573u, 0x7058CE4Eu, 0x7188E606u, 0x00E5AB33u, 0xD258B060u, 0x72766564u];
    static readonly uint[] ShaK =
    [
        0x428A2F98u, 0x71374491u, 0xB5C0FBCFu, 0xE9B5DBA5u, 0x3956C25Bu, 0x59F111F1u, 0x923F82A4u, 0xAB1C5ED5u,
        0xD807AA98u, 0x12835B01u, 0x243185BEu, 0x550C7DC3u, 0x72BE5D74u, 0x80DEB1FEu, 0x9BDC06A7u, 0xC19BF174u,
        0xE49B69C1u, 0xEFBE4786u, 0x0FC19DC6u, 0x240CA1CCu, 0x2DE92C6Fu, 0x4A7484AAu, 0x5CB0A9DCu, 0x76F988DAu,
        0x983E5152u, 0xA831C66Du, 0xB00327C8u, 0xBF597FC7u, 0xC6E00BF3u, 0xD5A79147u, 0x06CA6351u, 0x14292967u,
        0x27B70A85u, 0x2E1B2138u, 0x4D2C6DFCu, 0x53380D13u, 0x650A7354u, 0x766A0ABBu, 0x81C2C92Eu, 0x92722C85u,
        0xA2BFE8A1u, 0xA81A664Bu, 0xC24B8B70u, 0xC76C51A3u, 0xD192E819u, 0xD6990624u, 0xF40E3585u, 0x106AA070u,
        0x19A4C116u, 0x1E376C08u, 0x2748774Cu, 0x34B0BCB5u, 0x391C0CB3u, 0x4ED8AA4Au, 0x5B9CCA4Fu, 0x682E6FF3u,
        0x748F82EEu, 0x78A5636Fu, 0x84C87814u, 0x8CC70208u, 0x90BEFFFAu, 0xA4506CEBu, 0xBEF9A3F7u, 0xC67178F2u,
    ];
    const uint ShaAdj = 0xC9DC06A7u, Sigma0Adj = 0x059C0B80u, Sigma1Adj = 0x000B92C0u, CsFactor = 0x82893933u, CsAdj0 = 0xF2F90B1Au, CsAdj1 = 0x0B1A0000u;
    static readonly (uint Coeff, uint Offset)[] CsCoeffs =
    [
        (0xE82E91B1u, 0xB32700D0u), (0x44DE24C6u, 0x88DFF51Du), (0x3BEB65BCu, 0x29514038u), (0xC89C5933u, 0xB328CBDFu),
        (0x8D1EC211u, 0xD405B4D5u), (0x314EF5D5u, 0x26E55F3Cu), (0xE92491B1u, 0x607801C6u), (0xF0A5B9D5u, 0x82B2C1FBu),
        (0x06064CF3u, 0xFA51A3DAu), (0xDA79FA60u, 0x207CC464u), (0xBED20560u, 0x3C3C74F3u), (0x89F9C9F8u, 0xD2D14B61u),
        (0x35FA38C6u, 0xBB04A2C1u), (0xCB49E3C6u, 0xC5626167u),
    ];

    static uint Rol16(uint v) => (v << 16) | (v >> 16);
    static uint Rotr(uint v, int n) => (v >> n) | (v << (32 - n));
    static uint Sigma0(uint v) => Rotr(v, 7) ^ Rotr(v, 18) ^ (v >> 3);
    static uint Sigma1(uint v) => Rotr(v, 17) ^ Rotr(v, 19) ^ (v >> 10);

    static void ShaRounds(uint[] st, uint[] w, int first)
    {
        uint a = st[0], b = st[1], c = st[2], d = st[3], e = st[4], f = st[5], g = st[6], h = st[7];
        for (int i = first; i < 64; i++)
        {
            var k = i == 14 && first == 14 ? ShaAdj : ShaK[i];
            var s1 = Rotr(e, 6) ^ Rotr(e, 11) ^ Rotr(e, 25);
            var ch = (e & f) ^ ((~e) & g);
            var t1 = h + s1 + ch + k + w[i];
            var s0 = Rotr(a, 2) ^ Rotr(a, 13) ^ Rotr(a, 22);
            var maj = (a & b) ^ (a & c) ^ (b & c);
            var t2 = s0 + maj;
            h = g; g = f; f = e; e = d + t1; d = c; c = b; b = a; a = t1 + t2;
        }
        st[0] += a; st[1] += b; st[2] += c; st[3] += d; st[4] += e; st[5] += f; st[6] += g; st[7] += h;
    }

    static byte[] TokenSha256(ReadOnlySpan<byte> data)
    {
        var w0 = new uint[64];
        w0[14] = (uint)((data[0] << 16) | (data[1] << 8) | data[2]);
        w0[15] = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(3, 4));
        for (int i = 16; i < 30; i++)
        {
            uint v = ShaSched[i - 16];
            if (i - 2 >= 14) v += i == 16 ? (Sigma1(w0[i - 2]) ^ Sigma1Adj) : Sigma1(w0[i - 2]);
            if (i - 7 >= 14) v += w0[i - 7];
            if (i - 15 >= 14) v += i == 29 ? (Sigma0(w0[i - 15]) ^ Sigma0Adj) : Sigma0(w0[i - 15]);
            w0[i] = v;
        }
        w0[30] = Sigma1(w0[28]) + w0[23] + Sigma0(w0[15]) + w0[14] + ShaAdj - ShaK[14];
        for (int i = 31; i < 64; i++) w0[i] = Sigma1(w0[i - 2]) + w0[i - 7] + Sigma0(w0[i - 15]) + w0[i - 16];

        var work0 = (uint[])ShaState.Clone();
        uint a = work0[0], b = work0[1], c = work0[2], d = work0[3], e = work0[4], f = work0[5], g = work0[6], h = work0[7];
        for (int i = 14; i < 64; i++)
        {
            var k = i == 14 ? ShaAdj : ShaK[i];
            var t1 = h + (Rotr(e, 6) ^ Rotr(e, 11) ^ Rotr(e, 25)) + (g ^ (e & (f ^ g))) + k + w0[i];
            var t2 = (Rotr(a, 2) ^ Rotr(a, 13) ^ Rotr(a, 22)) + ((a & b) | (c & (a | b)));
            h = g; g = f; f = e; e = d + t1; d = c; c = b; b = a; a = t1 + t2;
        }
        uint[] wInit = [ShaInit[0] + a, ShaInit[1] + b, ShaInit[2] + c, ShaInit[3] + d, ShaInit[4] + e, ShaInit[5] + f, ShaInit[6] + g, ShaInit[7] + h];

        var rem = data.Slice(7);
        ulong totalLen = 57UL + (ulong)data.Length;
        int padZeros = (int)((55 - (long)(totalLen % 64) + 64) % 64);
        var blocks = new byte[rem.Length + 1 + padZeros + 8];
        rem.CopyTo(blocks);
        blocks[rem.Length] = 0x80;
        BinaryPrimitives.WriteUInt64BigEndian(blocks.AsSpan(blocks.Length - 8), totalLen * 8UL);

        var st = (uint[])wInit.Clone();
        var w = new uint[64];
        for (int off = 0; off < blocks.Length; off += 64)
        {
            for (int i = 0; i < 16; i++) w[i] = BinaryPrimitives.ReadUInt32BigEndian(blocks.AsSpan(off + i * 4, 4));
            for (int i = 16; i < 64; i++) w[i] = Sigma1(w[i - 2]) + w[i - 7] + Sigma0(w[i - 15]) + w[i - 16];
            ShaRounds(st, w, 0);
        }
        var outBytes = new byte[32];
        for (int i = 0; i < 8; i++) BinaryPrimitives.WriteUInt32BigEndian(outBytes.AsSpan(i * 4, 4), st[i]);
        return outBytes;
    }

    static (uint First, uint Second) Cs64(ReadOnlySpan<byte> data, ReadOnlySpan<byte> digest)
    {
        uint ka = BinaryPrimitives.ReadUInt32LittleEndian(digest.Slice(0, 4)) | 1u;
        uint kb = BinaryPrimitives.ReadUInt32LittleEndian(digest.Slice(4, 4)) | 1u;
        uint fa = ka * CsFactor, fb = kb * CsFactor;

        var raw = new byte[1 + data.Length];
        raw[0] = 0;
        data.CopyTo(raw.AsSpan(1));
        int rem = (-raw.Length % 4 + 4) % 4;
        var padded = new byte[raw.Length + rem];
        raw.CopyTo(padded, 0);
        int wc = padded.Length / 4;
        if (wc % 2 == 1) wc++;

        var terms = new uint[CsCoeffs.Length + wc];
        var offsets = new uint[CsCoeffs.Length + wc];
        for (int i = 0; i < CsCoeffs.Length; i++)
        {
            terms[i] = CsCoeffs[i].Coeff * (i % 2 == 0 ? fa : fb);
            offsets[i] = CsCoeffs[i].Offset;
        }
        for (int i = 0; i < wc; i++)
        {
            uint word = i * 4 + 4 <= padded.Length ? BinaryPrimitives.ReadUInt32LittleEndian(padded.AsSpan(i * 4, 4)) : 0u;
            uint term = word * (i % 2 == 0 ? ka : kb);
            uint off = Rol16(word) * (i % 2 == 0 ? 0xEF0569FBu : 0xC31713DBu);
            if (i == 0) { term += CsAdj0 * fa; off += CsAdj1; }
            terms[CsCoeffs.Length + i] = term;
            offsets[CsCoeffs.Length + i] = off;
        }

        uint swapAcc = 0, swapLast = 0, state = 0, acc = 0;
        for (int i = 0; i < terms.Length; i += 2)
        {
            uint x = terms[i], y = terms[i + 1];
            uint t = Rol16(offsets[i] + x);
            uint q = t * 0x76F50F34u;
            swapAcc += Rol16(q) * 0xC3EFEA97u + q;

            t = Rol16(offsets[i + 1] + y);
            q = t * 0x1881CE3Cu;
            swapLast = Rol16(q) * 0x35BD1EC9u + q;
            swapAcc += swapLast;

            state = state * ka + x;
            state = Rol16(state) * 0xCF98B111u;
            state = Rol16(state) * 0x87085B9Fu;
            state = Rol16(state) * 0x12CEB96Du;
            state = Rol16(state) * 0x257E1D83u;
            acc += state;

            t = state * kb + y;
            t = Rol16(t) * 0xA27416F5u;
            t = Rol16(t) * 0xD38396FFu;
            state = Rol16(Rol16(t) * 0x7C932B89u) * 0xBFA49F69u;
            acc += state;
        }
        return (swapLast ^ state, swapAcc ^ acc);
    }

    public static string GenerateGecV2(double? unixSeconds = null)
    {
        double skew;
        lock (_skewGate) skew = _clockSkewSeconds;
        double ts = (unixSeconds ?? (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0 + skew)) + 11644473600.0;
        ts -= ts % 300.0;
        long ticks = (long)(ts * 10_000_000.0);
        var bytes = Encoding.ASCII.GetBytes($"{ticks}{TrustedClientToken}");
        var digest = TokenSha256(bytes);
        var (c0, c1) = Cs64(bytes, digest);
        Span<byte> cs = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(cs[..4], c0);
        BinaryPrimitives.WriteUInt32LittleEndian(cs[4..], c1);
        return $"{Convert.ToHexString(cs)}-{Convert.ToHexString(digest)}";
    }

    // ---- WebSocket speech synthesis ----

    static string CleanSpeechText(string text)
    {
        // Strip markdown emphasis/code markers cleanly so Edge TTS reads natural prose
        var t = Regex.Replace(text, @"[`*_~]+", "");
        return Regex.Replace(t, @"\s+", " ").Trim();
    }

    static string LocaleFromVoice(string voice)
    {
        var m = Regex.Match(voice, @"^([a-z]{2,3}-[A-Z]{2})");
        return m.Success ? m.Groups[1].Value : "en-US";
    }

    public static async Task<float[]> SynthesizePcm(string text, string voice, string rate, CancellationToken c)
    {
        var clean = CleanSpeechText(text);
        if (clean.Length == 0) return [];

        for (int attempt = 0; attempt < 2; attempt++)
        {
            var connId = Guid.NewGuid().ToString("N");
            var gec = GenerateGecV2();
            var url = $"{WssBase}?TrustedClientToken={TrustedClientToken}&Sec-MS-GEC={gec}&Sec-MS-GEC-Version={SecMsGecVersion}&ConnectionId={connId}";

            using var ws = new ClientWebSocket();
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
            ws.Options.CollectHttpResponseDetails = true;
            ws.Options.SetRequestHeader("Origin", EdgeOrigin);
            ws.Options.SetRequestHeader("User-Agent", EdgeUa);
            ws.Options.SetRequestHeader("Accept-Language", "en-US,en;q=0.9");
            ws.Options.SetRequestHeader("Pragma", "no-cache");
            ws.Options.SetRequestHeader("Cache-Control", "no-cache");
            ws.Options.SetRequestHeader("Cookie", $"muid={Guid.NewGuid():N};".ToUpperInvariant());

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(c);
            cts.CancelAfter(20000);
            try
            {
                await ws.ConnectAsync(new Uri(url), cts.Token);
            }
            catch (WebSocketException) when (attempt == 0 && (int)ws.HttpStatusCode == 403 && ws.HttpResponseHeaders != null && ws.HttpResponseHeaders.TryGetValue("Date", out var vals))
            {
                var dateStr = vals.FirstOrDefault();
                if (dateStr != null && DateTimeOffset.TryParse(dateStr, out var serverDate))
                {
                    lock (_skewGate) _clockSkewSeconds = (serverDate - DateTimeOffset.UtcNow).TotalSeconds;
                    continue;
                }
                throw;
            }

            var cfgJson = JsonSerializer.Serialize(new
            {
                context = new
                {
                    synthesis = new
                    {
                        audio = new
                        {
                            metadataoptions = new { sentenceBoundaryEnabled = "false", wordBoundaryEnabled = "false" },
                            outputFormat = "audio-24khz-48kbitrate-mono-mp3",
                        },
                    },
                },
            });
            var cfgMsg = $"Content-Type:application/json; charset=utf-8\r\nPath:speech.config\r\n\r\n{cfgJson}";
            await ws.SendAsync(Encoding.UTF8.GetBytes(cfgMsg), WebSocketMessageType.Text, true, cts.Token);

            var lang = LocaleFromVoice(voice);
            var safeText = SecurityElement.Escape(clean) ?? clean;
            var ssml = $"<speak version='1.0' xmlns='http://www.w3.org/2001/10/synthesis' xml:lang='{lang}'><voice name='{voice}'><prosody pitch='+0Hz' rate='{rate}' volume='+0%'>{safeText}</prosody></voice></speak>";
            var ssmlMsg = $"X-RequestId:{Guid.NewGuid():N}\r\nContent-Type:application/ssml+xml\r\nPath:ssml\r\n\r\n{ssml}";
            await ws.SendAsync(Encoding.UTF8.GetBytes(ssmlMsg), WebSocketMessageType.Text, true, cts.Token);

            using var mp3 = new MemoryStream();
            var buf = new byte[32768];
            using var frameBuf = new MemoryStream();

            while (ws.State == WebSocketState.Open)
            {
                frameBuf.SetLength(0);
                WebSocketReceiveResult res;
                do
                {
                    res = await ws.ReceiveAsync(buf, cts.Token);
                    if (res.MessageType == WebSocketMessageType.Close) goto Done;
                    frameBuf.Write(buf, 0, res.Count);
                }
                while (!res.EndOfMessage);

                if (res.MessageType == WebSocketMessageType.Text)
                {
                    var txt = Encoding.UTF8.GetString(frameBuf.GetBuffer(), 0, (int)frameBuf.Length);
                    if (txt.Contains("Path:turn.end", StringComparison.Ordinal)) break;
                }
                else if (res.MessageType == WebSocketMessageType.Binary)
                {
                    AppendAudioFrame(frameBuf.GetBuffer(), (int)frameBuf.Length, mp3);
                }
            }
            Done:
            if (mp3.Length == 0) return [];
            return Mp3ToPcm24k(mp3.ToArray());
        }
        return [];
    }

    static void AppendAudioFrame(byte[] frame, int len, MemoryStream mp3)
    {
        var span = frame.AsSpan(0, len);
        if (span.Length < 2) return;
        var marker = "Path:audio\r\n"u8;
        int hdrLen = (span[0] << 8) | span[1];
        if (hdrLen + 2 <= span.Length)
        {
            if (span.Slice(2, hdrLen).IndexOf(marker) >= 0)
                mp3.Write(span[(2 + hdrLen)..]);
        }
        else
        {
            int idx = span.IndexOf(marker);
            if (idx >= 0) mp3.Write(span[(idx + marker.Length)..]);
        }
    }

    // ---- Pure Windows Media Foundation MP3 -> 24 kHz mono float[] decoder ----

    [DllImport("mfplat.dll")] static extern int MFStartup(uint version, uint dwFlags);
    [DllImport("mfplat.dll")] static extern int MFCreateMFByteStreamOnStream(nint pStream, out nint ppByteStream);
    [DllImport("mfplat.dll")] static extern int MFCreateMediaType(out nint ppMFType);
    [DllImport("mfreadwrite.dll")] static extern int MFCreateSourceReaderFromByteStream(nint pByteStream, nint pAttributes, out nint ppSourceReader);
    [DllImport("shlwapi.dll")] static extern nint SHCreateMemStream(byte[] pInit, uint cbInit);

    static readonly Guid MfMtMajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    static readonly Guid MfMtSubtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    static readonly Guid MfMtAudioNumChannels = new("37e48bf5-645e-4c5b-89de-ada9e29b696a");
    static readonly Guid MfMtAudioSamplesPerSecond = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
    static readonly Guid MfMtAudioBitsPerSample = new("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");
    static readonly Guid MfMediaTypeAudio = new("73647561-0000-0010-8000-00AA00389B71");
    static readonly Guid MfAudioFormatPcm = new("00000001-0000-0010-8000-00AA00389B71");

    static volatile bool _mfStarted;
    static void EnsureMf() { if (!_mfStarted) { Marshal.ThrowExceptionForHR(MFStartup(0x00020070, 0)); _mfStarted = true; } }

    [ComImport, Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFAttributes
    {
        void GetItem(); void GetItemType(); void CompareItem(); void Compare(); void GetUINT32(); void GetUINT64(); void GetDouble();
        void GetGUID(); void GetStringLength(); void GetString(); void GetAllocatedString(); void GetBlobSize(); void GetBlob();
        void GetAllocatedBlob(); void GetUnknown();
        [PreserveSig] int SetItem(); void DeleteItem(); void DeleteAllItems();
        [PreserveSig] int SetUINT32(ref Guid key, uint val);
        void SetUINT64(); void SetDouble();
        [PreserveSig] int SetGUID(ref Guid key, ref Guid val);
    }

    [ComImport, Guid("70ae66f2-c809-4e4f-8915-bdcb406b7993"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFSourceReader
    {
        [PreserveSig] int GetStreamSelection(uint idx, out int sel);
        [PreserveSig] int SetStreamSelection(uint idx, int sel);
        [PreserveSig] int GetNativeMediaType(uint idx, uint typeIdx, out nint type);
        [PreserveSig] int GetCurrentMediaType(uint idx, out nint type);
        [PreserveSig] int SetCurrentMediaType(uint idx, nint reserved, nint type);
        [PreserveSig] int SetCurrentPosition();
        [PreserveSig] int ReadSample(uint idx, uint flags, out uint actualIdx, out uint streamFlags, out long ts, out IMFSample? sample);
    }

    [ComImport, Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFSample
    {
        void GetItem(); void GetItemType(); void CompareItem(); void Compare(); void GetUINT32(); void GetUINT64(); void GetDouble();
        void GetGUID(); void GetStringLength(); void GetString(); void GetAllocatedString(); void GetBlobSize(); void GetBlob();
        void GetAllocatedBlob(); void GetUnknown(); void SetItem(); void DeleteItem(); void DeleteAllItems(); void SetUINT32();
        void SetUINT64(); void SetDouble(); void SetGUID(); void SetString(); void SetBlob(); void SetUnknown(); void LockStore(); void UnlockStore(); void GetCount(); void GetItemByIndex(); void CopyAllItems();
        void GetSampleFlags(); void SetSampleFlags(); void GetSampleTime(); void SetSampleTime(); void GetSampleDuration(); void SetSampleDuration(); void GetBufferCount(); void GetBufferByIndex();
        [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer buffer);
    }

    [ComImport, Guid("045FA593-8799-42b8-BC8D-8968C6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFMediaBuffer
    {
        [PreserveSig] int Lock(out nint data, out uint maxLen, out uint curLen);
        [PreserveSig] int Unlock();
        [PreserveSig] int GetCurrentLength(out uint curLen);
    }

    public static float[] Mp3ToPcm24k(byte[] mp3)
    {
        if (mp3.Length == 0) return [];
        EnsureMf();
        nint istream = 0, byteStream = 0, readerPtr = 0, mediaTypePtr = 0;
        try
        {
            istream = SHCreateMemStream(mp3, (uint)mp3.Length);
            if (istream == 0) throw new InvalidOperationException("SHCreateMemStream failed.");
            Marshal.ThrowExceptionForHR(MFCreateMFByteStreamOnStream(istream, out byteStream));
            Marshal.ThrowExceptionForHR(MFCreateSourceReaderFromByteStream(byteStream, 0, out readerPtr));
            var reader = (IMFSourceReader)Marshal.GetObjectForIUnknown(readerPtr);

            Marshal.ThrowExceptionForHR(MFCreateMediaType(out mediaTypePtr));
            var attr = (IMFAttributes)Marshal.GetObjectForIUnknown(mediaTypePtr);
            var gMajor = MfMtMajorType; var gAudio = MfMediaTypeAudio;
            var gSub = MfMtSubtype; var gPcm = MfAudioFormatPcm;
            var gCh = MfMtAudioNumChannels; var gRate = MfMtAudioSamplesPerSecond; var gBits = MfMtAudioBitsPerSample;
            Marshal.ThrowExceptionForHR(attr.SetGUID(ref gMajor, ref gAudio));
            Marshal.ThrowExceptionForHR(attr.SetGUID(ref gSub, ref gPcm));
            Marshal.ThrowExceptionForHR(attr.SetUINT32(ref gCh, 1));
            Marshal.ThrowExceptionForHR(attr.SetUINT32(ref gRate, 24000));
            Marshal.ThrowExceptionForHR(attr.SetUINT32(ref gBits, 16));

            const uint FirstAudio = 0xFFFFFFFD;
            Marshal.ThrowExceptionForHR(reader.SetCurrentMediaType(FirstAudio, 0, mediaTypePtr));

            var samples = new List<float>(mp3.Length * 4);
            while (true)
            {
                Marshal.ThrowExceptionForHR(reader.ReadSample(FirstAudio, 0, out _, out uint flags, out _, out var sample));
                if ((flags & 2) != 0 || sample == null) break; // MF_SOURCE_READERF_ENDOFSTREAM = 2
                try
                {
                    Marshal.ThrowExceptionForHR(sample.ConvertToContiguousBuffer(out var buf));
                    try
                    {
                        Marshal.ThrowExceptionForHR(buf.Lock(out var ptr, out _, out uint len));
                        try
                        {
                            int n = (int)(len / 2);
                            var tmp = new short[n];
                            Marshal.Copy(ptr, tmp, 0, n);
                            for (int i = 0; i < n; i++) samples.Add(tmp[i] / 32768f);
                        }
                        finally { _ = buf.Unlock(); }
                    }
                    finally { Marshal.ReleaseComObject(buf); }
                }
                finally { Marshal.ReleaseComObject(sample); }
            }
            return [.. samples];
        }
        finally
        {
            if (mediaTypePtr != 0) Marshal.Release(mediaTypePtr);
            if (readerPtr != 0) Marshal.Release(readerPtr);
            if (byteStream != 0) Marshal.Release(byteStream);
            if (istream != 0) Marshal.Release(istream);
        }
    }
}
