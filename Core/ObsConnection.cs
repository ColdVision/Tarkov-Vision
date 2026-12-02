using System.Drawing.Imaging;
using System.Globalization;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TarkovVision.Core;

internal sealed record ObsCurveSettings(
    int MaxShadowLift = 75,
    int MaxGamma = 135,
    int MaxHighlightRolloff = 70,
    int Contrast = 26,
    int TargetShadow = 16,
    int Vibrance = 62)
{
    internal static ObsCurveSettings FromPreset(VisionPreset p) => new(
        p.MaxShadowLift, p.MaxGamma, p.MaxHighlightRolloff, p.Contrast, p.TargetShadow, p.Vibrance);

    internal VisionPreset ToPreset(VisionPreset template) => template with
    {
        MaxShadowLift = Math.Clamp(MaxShadowLift, 0, 100),
        MaxGamma = Math.Clamp(MaxGamma, 100, 180),
        MaxHighlightRolloff = Math.Clamp(MaxHighlightRolloff, 0, 100),
        Contrast = Math.Clamp(Contrast, 0, 50),
        TargetShadow = Math.Clamp(TargetShadow, 8, 28),
        Vibrance = Math.Clamp(Vibrance, 0, 100)
    };
}

internal sealed record ObsSettings(
    int Port = 4455,
    string Password = "",
    string Source = "",
    bool Enabled = false,
    ObsCurveSettings? Curve = null)
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TarkovVision", "obs.json");

    internal ObsCurveSettings EffectiveCurve => Curve ?? new ObsCurveSettings();

    internal static ObsSettings Load(string? path = null)
    {
        path ??= FilePath;
        if (!File.Exists(path))
            return new ObsSettings();

        var saved = JsonSerializer.Deserialize<ObsSettings>(File.ReadAllText(path)) ?? new ObsSettings();
        if (saved.Port is < 1 or > 65535)
            throw new InvalidDataException(Language.Text(
                "В настройках OBS сохранён неверный порт.",
                "The saved OBS port is invalid."));

        string password = saved.Password.Length == 0
            ? ""
            : Encoding.UTF8.GetString(ProtectedData.Unprotect(
                Convert.FromBase64String(saved.Password), null, DataProtectionScope.CurrentUser));
        var c = saved.Curve ?? new ObsCurveSettings();
        return saved with
        {
            Password = password,
            Curve = new ObsCurveSettings(
                Math.Clamp(c.MaxShadowLift, 0, 100),
                Math.Clamp(c.MaxGamma, 100, 180),
                Math.Clamp(c.MaxHighlightRolloff, 0, 100),
                Math.Clamp(c.Contrast, 0, 50),
                Math.Clamp(c.TargetShadow, 8, 28),
                Math.Clamp(c.Vibrance, 0, 100))
        };
    }

    internal void Save(string? path = null)
    {
        path ??= FilePath;
        string stored = Password.Length == 0
            ? ""
            : Convert.ToBase64String(ProtectedData.Protect(
                Encoding.UTF8.GetBytes(Password), null, DataProtectionScope.CurrentUser));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this with { Password = stored, Curve = EffectiveCurve }));
        File.Move(tmp, path, overwrite: true);
    }
}

internal static class Lut3DGenerator
{
    // Native OBS 512x512 HALD 3D LUT = 64x64x64 cube (8x8 tiles of 64x64).
    internal const int CubeSize = 64;
    internal const int ImageSize = 512;

    private static readonly string LutDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TarkovVision", "obs-luts");

    internal static string WriteNextLutPng(in CurveParams curve, int vibrancePercent, ref bool useSlotB, string? directory = null)
    {
        directory ??= LutDirectory;
        Directory.CreateDirectory(directory);
        useSlotB = !useSlotB;
        string targetPath = Path.Combine(directory, useSlotB ? "tarkov_vision_b.png" : "tarkov_vision_a.png");
        string tmpPath = targetPath + ".tmp";

        using var bmp = BuildLutBitmap(curve, vibrancePercent);
        bmp.Save(tmpPath, ImageFormat.Png);
        File.Move(tmpPath, targetPath, overwrite: true);
        return targetPath;
    }

    internal static unsafe Bitmap BuildLutBitmap(in CurveParams curve, int vibrancePercent)
    {
        double satScale = 1.0 + (Math.Clamp(vibrancePercent, 0, 100) - 50) / 50.0;
        bool applySat = Math.Abs(satScale - 1.0) > 0.005;

        var eval = new double[CubeSize];
        for (int i = 0; i < CubeSize; i++)
            eval[i] = ToneCurve.Evaluate(i / (double)(CubeSize - 1), curve);

        var bmp = new Bitmap(ImageSize, ImageSize, PixelFormat.Format24bppRgb);
        var rect = new Rectangle(0, 0, ImageSize, ImageSize);
        var data = bmp.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
        try
        {
            byte* basePtr = (byte*)data.Scan0;
            int stride = data.Stride;

            for (int b = 0; b < CubeSize; b++)
            {
                int tileX = (b & 7) * CubeSize;
                int tileY = (b >> 3) * CubeSize;
                double baseB = eval[b];

                for (int g = 0; g < CubeSize; g++)
                {
                    byte* row = basePtr + (nint)(tileY + g) * stride + tileX * 3;
                    double baseG = eval[g];

                    for (int r = 0; r < CubeSize; r++)
                    {
                        double rr = eval[r];
                        double gg = baseG;
                        double bb = baseB;

                        if (applySat)
                        {
                            double luma = 0.2126 * rr + 0.7152 * gg + 0.0722 * bb;
                            rr = Math.Clamp(luma + (rr - luma) * satScale, 0.0, 1.0);
                            gg = Math.Clamp(luma + (gg - luma) * satScale, 0.0, 1.0);
                            bb = Math.Clamp(luma + (bb - luma) * satScale, 0.0, 1.0);
                        }

                        int off = r * 3;
                        // Format24bppRgb is BGR in memory
                        row[off] = (byte)Math.Clamp((int)Math.Round(bb * 255.0), 0, 255);
                        row[off + 1] = (byte)Math.Clamp((int)Math.Round(gg * 255.0), 0, 255);
                        row[off + 2] = (byte)Math.Clamp((int)Math.Round(rr * 255.0), 0, 255);
                    }
                }
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }
        return bmp;
    }
}

internal sealed class ObsConnection : IDisposable
{
    internal const string FilterName = "TarkovVision · LUT";
    internal const string FilterKind = "clut_filter";

    private readonly ClientWebSocket socket = new();
    private readonly byte[] receiveBuffer = new byte[4096];
    private const int MaxMessageBytes = 4 * 1024 * 1024;
    private int nextRequest;
    private readonly HashSet<string> verifiedSources = new(StringComparer.Ordinal);

    internal bool IsOpen => socket.State == WebSocketState.Open;

    internal static string Authentication(string password, string salt, string challenge)
    {
        static string Hash(string value) => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        return Hash(Hash(password + salt) + challenge);
    }

    internal static async Task<ObsConnection> ConnectAsync(ObsSettings settings, CancellationToken token)
    {
        var connection = new ObsConnection();
        try
        {
            connection.socket.Options.Proxy = null;
            await connection.socket.ConnectAsync(new Uri($"ws://127.0.0.1:{settings.Port}/"), token).ConfigureAwait(false);
            var hello = await connection.ReceiveAsync(token).ConfigureAwait(false);
            if (hello.GetProperty("op").GetInt32() != 0)
                throw new InvalidDataException(Language.Text(
                    "На указанном порту ожидается OBS WebSocket 5.",
                    "Expected an OBS WebSocket 5 server on the specified port."));

            var identify = new Dictionary<string, object> { ["rpcVersion"] = 1, ["eventSubscriptions"] = 0 };
            if (hello.GetProperty("d").TryGetProperty("authentication", out var auth))
            {
                if (settings.Password.Length == 0)
                    throw new InvalidOperationException(Language.Text(
                        "В OBS включена авторизация. Введи пароль WebSocket.",
                        "OBS requires authentication. Enter the WebSocket password."));
                identify["authentication"] = Authentication(
                    settings.Password,
                    auth.GetProperty("salt").GetString()!,
                    auth.GetProperty("challenge").GetString()!);
            }

            await connection.SendAsync(new { op = 1, d = identify }, token).ConfigureAwait(false);
            var ready = await connection.ReceiveAsync(token).ConfigureAwait(false);
            if (ready.GetProperty("op").GetInt32() != 2)
                throw new InvalidDataException(Language.Text(
                    "OBS отклонил подключение.",
                    "OBS rejected the connection."));
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    internal async Task<string[]> SourcesAsync(CancellationToken token)
    {
        var inputs = await RequestAsync("GetInputList", new { }, token).ConfigureAwait(false);
        var scenes = await RequestAsync("GetSceneList", new { }, token).ConfigureAwait(false);
        return inputs.GetProperty("inputs").EnumerateArray().Select(i => i.GetProperty("inputName").GetString()!)
            .Concat(scenes.GetProperty("scenes").EnumerateArray().Select(i => i.GetProperty("sceneName").GetString()!))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(x => x, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    internal async Task ApplyLutAsync(string source, string lutPath, CancellationToken token)
    {
        object filterSettings = new
        {
            image_path = lutPath,
            clut_amount = 1.0
        };

        if (verifiedSources.Contains(source))
        {
            try
            {
                await RequestAsync("SetSourceFilterSettings", new
                {
                    sourceName = source,
                    filterName = FilterName,
                    filterSettings,
                    overlay = true
                }, token).ConfigureAwait(false);
                return;
            }
            catch
            {
                verifiedSources.Remove(source);
            }
        }

        var response = await RequestAsync("GetSourceFilterList", new { sourceName = source }, token).ConfigureAwait(false);
        foreach (var filter in response.GetProperty("filters").EnumerateArray())
        {
            if (filter.GetProperty("filterName").GetString() != FilterName)
                continue;
            string? kind = filter.GetProperty("filterKind").GetString();
            if (kind != FilterKind)
                throw new InvalidOperationException(Language.Text(
                    "В OBS уже есть одноимённый фильтр другого типа. Переименуй или удали его.",
                    "OBS already has a filter with this name and a different type. Rename or remove it."));

            await RequestAsync("SetSourceFilterSettings", new
            {
                sourceName = source,
                filterName = FilterName,
                filterSettings,
                overlay = true
            }, token).ConfigureAwait(false);

            if (!filter.GetProperty("filterEnabled").GetBoolean())
                await RequestAsync("SetSourceFilterEnabled", new
                {
                    sourceName = source,
                    filterName = FilterName,
                    filterEnabled = true
                }, token).ConfigureAwait(false);

            verifiedSources.Add(source);
            return;
        }

        await RequestAsync("CreateSourceFilter", new
        {
            sourceName = source,
            filterName = FilterName,
            filterKind = FilterKind,
            filterSettings
        }, token).ConfigureAwait(false);
        verifiedSources.Add(source);
    }

    internal async Task DisableAsync(string source, CancellationToken token)
    {
        verifiedSources.Remove(source);
        var response = await RequestAsync("GetSourceFilterList", new { sourceName = source }, token).ConfigureAwait(false);
        foreach (var filter in response.GetProperty("filters").EnumerateArray())
        {
            if (filter.GetProperty("filterName").GetString() == FilterName
                && filter.GetProperty("filterKind").GetString() == FilterKind
                && filter.GetProperty("filterEnabled").GetBoolean())
            {
                await RequestAsync("SetSourceFilterEnabled", new
                {
                    sourceName = source,
                    filterName = FilterName,
                    filterEnabled = false
                }, token).ConfigureAwait(false);
            }
        }
    }

    internal async Task SaveScreenshotAsync(string source, string filePath, CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        await RequestAsync("SaveSourceScreenshot", new
        {
            sourceName = source,
            imageFormat = "png",
            imageFilePath = filePath,
            imageCompressionQuality = -1
        }, token).ConfigureAwait(false);
    }

    private Task SendAsync(object payload, CancellationToken token) =>
        socket.SendAsync(new ArraySegment<byte>(JsonSerializer.SerializeToUtf8Bytes(payload)),
            WebSocketMessageType.Text, true, token);

    private async Task<JsonElement> ReceiveAsync(CancellationToken token)
    {
        var frame = await ReceiveFrameAsync(token).ConfigureAwait(false);
        if (frame.EndOfMessage)
            return ParseMessage(receiveBuffer.AsMemory(0, frame.Count));

        using var message = new MemoryStream();
        message.Write(receiveBuffer, 0, frame.Count);
        while (!frame.EndOfMessage)
        {
            frame = await ReceiveFrameAsync(token).ConfigureAwait(false);
            if (message.Length + frame.Count > MaxMessageBytes)
                throw new InvalidDataException(Language.Text(
                    "OBS прислал слишком большой или неподдерживаемый ответ.",
                    "OBS returned an oversized or unsupported response."));
            message.Write(receiveBuffer, 0, frame.Count);
        }
        return ParseMessage(message.GetBuffer().AsMemory(0, (int)message.Length));
    }

    private async ValueTask<ValueWebSocketReceiveResult> ReceiveFrameAsync(CancellationToken token)
    {
        var frame = await socket.ReceiveAsync(receiveBuffer.AsMemory(), token).ConfigureAwait(false);
        if (frame.MessageType == WebSocketMessageType.Close)
        {
            if ((int?)socket.CloseStatus == 4009)
                throw new InvalidOperationException(Language.Text(
                    "OBS отклонил пароль WebSocket.",
                    "OBS rejected the WebSocket password."));
            throw new WebSocketException(Language.Text(
                "OBS закрыл соединение.",
                "OBS closed the connection."));
        }
        if (frame.MessageType != WebSocketMessageType.Text)
            throw new InvalidDataException(Language.Text(
                "OBS прислал неподдерживаемый ответ.",
                "OBS returned an unsupported response."));
        return frame;
    }

    private static JsonElement ParseMessage(ReadOnlyMemory<byte> message)
    {
        using var document = JsonDocument.Parse(message);
        return document.RootElement.Clone();
    }

    private async Task<JsonElement> RequestAsync(string type, object data, CancellationToken token)
    {
        string id = (++nextRequest).ToString(CultureInfo.InvariantCulture);
        await SendAsync(new { op = 6, d = new { requestType = type, requestId = id, requestData = data } }, token).ConfigureAwait(false);
        while (true)
        {
            var msg = await ReceiveAsync(token).ConfigureAwait(false);
            if (msg.GetProperty("op").GetInt32() != 7)
                continue;
            var d = msg.GetProperty("d");
            if (!d.GetProperty("requestId").ValueEquals(id))
                continue;
            var result = d.GetProperty("requestStatus");
            if (!result.GetProperty("result").GetBoolean())
            {
                int code = result.GetProperty("code").GetInt32();
                throw new InvalidOperationException(Language.Text(
                    $"OBS отклонил {type} ({code}). Проверь источник и фильтр.",
                    $"OBS rejected {type} ({code}). Check the source and filter."));
            }
            return d.TryGetProperty("responseData", out var response) ? response : default;
        }
    }

    public void Dispose() => socket.Dispose();
}

internal static class ObsErrors
{
    internal static string Message(Exception error) => error switch
    {
        OperationCanceledException => Language.Text(
            "OBS не ответил вовремя. Проверь, запущен ли сервер WebSocket.",
            "OBS timed out. Check that the WebSocket server is running."),
        WebSocketException => Language.Text(
            "Нет соединения с OBS. Проверь сервер WebSocket, порт и пароль.",
            "Could not connect to OBS. Check the WebSocket server, port, and password."),
        _ => error.Message
    };
}
