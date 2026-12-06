using Newtonsoft.Json.Linq;
using System.Text;

namespace GTerm.MCP
{
    internal enum LuaRealm
    {
        Client,
        Server,
    }

    internal enum GameFileOutcome
    {
        /// <summary>The command did not round-trip (disconnected, error, etc.).</summary>
        Failed,

        /// <summary>No result came back, the reader script never ran (e.g. sv_allowcslua on client).</summary>
        NotExecuted,

        /// <summary>The game ran the reader but file.Read returned nil, not readable in this realm.</summary>
        NotReadable,

        /// <summary>Contents retrieved.</summary>
        Ok,
    }

    internal sealed class GameFileResult
    {
        public GameFileOutcome Outcome { get; init; }
        public string? Content { get; init; }
        public long Size { get; init; }
        public bool Truncated { get; init; }
        public bool LooksBinary { get; init; }
        public string? Error { get; init; }

        internal static GameFileResult Fail(string error) => new() { Outcome = GameFileOutcome.Failed, Error = error };
    }

    internal enum RelayOutcome
    {
        /// <summary>The command did not round-trip (disconnected, error, etc.).</summary>
        Failed,

        /// <summary>No sentinel came back: the script never ran in that realm.</summary>
        NotExecuted,

        /// <summary>The script ran and reported a problem of its own (see Error).</summary>
        Refused,

        /// <summary>Content retrieved.</summary>
        Ok,
    }

    internal sealed class RelayResult
    {
        public RelayOutcome Outcome { get; init; }
        public string? Content { get; init; }
        public bool Truncated { get; init; }
        public string? Error { get; init; }

        internal static RelayResult Fail(string error) => new() { Outcome = RelayOutcome.Failed, Error = error };
    }

    internal enum ScreenCaptureOutcome
    {
        /// <summary>The command did not round-trip (disconnected, error, etc.).</summary>
        Failed,

        /// <summary>No sentinel came back: the capture script never ran, or no frame was ever rendered.</summary>
        NotExecuted,

        /// <summary>The hook ran but render.Capture refused (see <see cref="ScreenCaptureResult.Error"/>).</summary>
        NotCaptured,

        /// <summary>Pixels retrieved.</summary>
        Ok,
    }

    internal sealed class ScreenCaptureResult
    {
        public ScreenCaptureOutcome Outcome { get; init; }
        public byte[]? Jpeg { get; init; }

        /// <summary>The game's real ScrW()/ScrH(), always reported so a caller can re-aim.</summary>
        public int ScreenWidth { get; init; }
        public int ScreenHeight { get; init; }

        /// <summary>The rectangle actually captured, after the game clamped it to the frame.</summary>
        public int RectX { get; init; }
        public int RectY { get; init; }
        public int RectWidth { get; init; }
        public int RectHeight { get; init; }

        /// <summary>The requested rectangle did not fit and had to be moved or shrunk.</summary>
        public bool Clamped { get; init; }

        public string? Error { get; init; }

        internal static ScreenCaptureResult Fail(string error) => new() { Outcome = ScreenCaptureOutcome.Failed, Error = error };
    }

    internal class LuaExecutor
    {
        private readonly CommandCollector Collector;

        /// <summary>GTerm-owned scratch directory. Anything left here is fair game for the sweeper.</summary>
        private static readonly string GTermLuaDir = "lua/gterm";

        private static readonly TimeSpan OrphanAge = TimeSpan.FromMinutes(2);

        // Source's Cbuf_AddText buffer is much smaller than the native module frame cap. Keep each
        // console frame short enough for the Lua command, file append and size acknowledgement.
        private const int RemoteScriptChunkChars = 100;
        private const int RemoteScriptChunksPerBatch = 1;
        private const int RemotePayloadChunkChars = 1800;
        private const int MaxRemoteScriptBytes = 512 * 1024;
        private const int MaxRemoteConsoleFrameBytes = 500;
        private const int MaxRemoteConsoleCommandBytes = 255;

        private const string TracebackFn = "__gterm_tb";

        private const string TracebackHandler =
            "local function " + TracebackFn + "(e) "
            + "local s = debug.traceback(tostring(e), 2) "
            + "local c = string.find(s, \"\\n%s*%[C%]: in function 'xpcall'\") "
            + "return string.sub(c and string.sub(s, 1, c - 1) or s, 1, 3000) "
            + "end";

        private static string EmitError(string messageExpression)
            => GTermSentinels.LuaEmit(GTermSentinels.LuaErr, $"util.TableToJSON({{err = {messageExpression}}})");

        internal LuaExecutor(CommandCollector collector)
        {
            this.Collector = collector;
        }

        /// <summary>Runs arbitrary user Lua, reporting syntax and runtime errors separately.</summary>
        public Task<LuaScriptResult> ExecuteLuaAsync(string luaCode, LuaRealm realm, int? collectionWindowMs = null, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(luaCode))
                return Task.FromResult(Failed("Lua code cannot be empty"));

            // Stop early on an error, but on success keep collecting for the whole window so late
            // asynchronous prints (timers, hooks, callbacks) are captured, that is what `timeout` is for.
            return RunScriptAsync(BuildRunner(luaCode), realm, [GTermSentinels.LuaOk, GTermSentinels.LuaErr], collectionWindowMs, cancellationToken,
                earlyExitMarkers: [GTermSentinels.LuaErr]);
        }

        /// <summary>Compile-checks Lua without executing it.</summary>
        public Task<LuaScriptResult> ValidateSyntaxAsync(string luaCode, LuaRealm realm, int? collectionWindowMs = null, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(luaCode))
                return Task.FromResult(Failed("Lua code cannot be empty"));

            return RunScriptAsync(BuildValidator(luaCode), realm, [GTermSentinels.SyntaxOk, GTermSentinels.SyntaxErr], collectionWindowMs, cancellationToken);
        }

        /// <summary>Asks the running game whether a path exists in its virtual filesystem.</summary>
        public Task<LuaScriptResult> CheckGameFileAsync(string path, LuaRealm realm, int? collectionWindowMs = null, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(path))
                return Task.FromResult(Failed("Path cannot be empty"));

            return RunScriptAsync(BuildFileCheck(path), realm, [GTermSentinels.File], collectionWindowMs, cancellationToken);
        }

        /// <summary>
        /// Reads a file's contents from the running game's virtual filesystem. The game reads the file
        /// and writes it to data/ (a "relay"); GTerm then reads that from disk. This sidesteps the
        /// 4096-char cap on print(), the console only carries a tiny status sentinel, never the content.
        /// </summary>
        public async Task<GameFileResult> ReadGameFileAsync(string path, string searchPath, LuaRealm realm, int maxBytes, int? collectionWindowMs = null, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(path))
                return GameFileResult.Fail("Path cannot be empty");

            if (realm == LuaRealm.Server)
                return await ReadRemoteGameFileAsync(path, searchPath, maxBytes, collectionWindowMs, cancellationToken);

            if (!GmodInterop.TryGetGmodPath(out string gmodPath, false))
                return GameFileResult.Fail("Could not find Garry's Mod installation path");

            // file.Write forces the name lowercase; the "N" GUID format is already lowercase, so the
            // path GTerm reads back matches exactly.
            string nonce = Guid.NewGuid().ToString("N");
            string relayRel = $"gterm/read_{nonce}.txt";  // relative to data/
            string relayDir = Path.Combine(gmodPath, "garrysmod", "data", "gterm");
            string relayDisk = Path.Combine(relayDir, $"read_{nonce}.txt");

            // Clear any relay left behind by a crash mid-read (the finally below handles the normal case).
            SweepOrphans(relayDir, "read_*.txt");

            try
            {
                LuaScriptResult run = await RunScriptAsync(
                    BuildReadGameFile(path, searchPath, relayRel), realm, [GTermSentinels.GameFile], collectionWindowMs, cancellationToken);

                if (!run.Success)
                    return GameFileResult.Fail(run.Error ?? "Read command failed");

                if (run.TryGetLuaError(out string luaError))
                    return GameFileResult.Fail($"Lua error in the reader: {luaError}");

                if (!run.TryGetSentinel(GTermSentinels.GameFile, out Sentinel sentinel))
                    return new GameFileResult { Outcome = GameFileOutcome.NotExecuted };

                JObject info = JObject.Parse(sentinel.Payload);
                bool read = info["read"]?.Value<bool>() ?? false;
                if (!read)
                    return new GameFileResult { Outcome = GameFileOutcome.NotReadable };

                bool wrote = info["wrote"]?.Value<bool>() ?? false;
                long size = info["size"]?.Value<long>() ?? 0;

                if (!wrote || !File.Exists(relayDisk))
                    return GameFileResult.Fail("The game read the file but could not relay it (file.Write failed or the relay path did not resolve on disk).");

                // Read only up to maxBytes+1 so we can tell whether it was truncated without loading a huge file.
                await using FileStream fs = new(relayDisk, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                int cap = maxBytes + 1;
                byte[] buffer = new byte[cap];
                int got = await fs.ReadAsync(buffer.AsMemory(0, cap), cancellationToken);

                bool truncated = got > maxBytes;
                int keep = truncated ? maxBytes : got;
                bool binary = LooksBinary(buffer, keep);
                string content = System.Text.Encoding.UTF8.GetString(buffer, 0, keep);

                return new GameFileResult
                {
                    Outcome = GameFileOutcome.Ok,
                    Content = content,
                    Size = size,
                    Truncated = truncated,
                    LooksBinary = binary,
                };
            }
            catch (Exception ex)
            {
                return GameFileResult.Fail($"Exception: {ex.Message}");
            }
            finally
            {
                TryDelete(relayDisk);
            }
        }

        /// <summary>
        /// Runs caller-built Lua that hands a payload back through a data/ relay file. The Lua gets
        /// the relay path (relative to data/) and must end by emitting a RELAY sentinel whose JSON
        /// is {ok=bool, err=string?}; on ok=true it must have file.Write'n the payload there.
        /// Same trick as ReadGameFileAsync, for payloads print() cannot carry.
        /// </summary>
        public async Task<RelayResult> RunWithRelayAsync(Func<string, string> buildLua, LuaRealm realm, int maxBytes, int? collectionWindowMs = null, CancellationToken cancellationToken = default)
        {
            if (realm == LuaRealm.Server)
                return await RunWithRemoteRelayAsync(buildLua, maxBytes, collectionWindowMs, cancellationToken);

            if (!GmodInterop.TryGetGmodPath(out string gmodPath, false))
                return RelayResult.Fail("Could not find Garry's Mod installation path");

            string nonce = Guid.NewGuid().ToString("N");
            string relayRel = $"gterm/relay_{nonce}.txt";
            string relayDir = Path.Combine(gmodPath, "garrysmod", "data", "gterm");
            string relayDisk = Path.Combine(relayDir, $"relay_{nonce}.txt");

            SweepOrphans(relayDir, "relay_*.txt");

            try
            {
                LuaScriptResult run = await RunScriptAsync(buildLua(relayRel), realm, [GTermSentinels.Relay], collectionWindowMs, cancellationToken);

                if (!run.Success)
                    return RelayResult.Fail(run.Error ?? "Relay command failed");

                if (run.TryGetLuaError(out string luaError))
                    return new RelayResult { Outcome = RelayOutcome.Refused, Error = $"Lua error: {luaError}" };

                if (!run.TryGetSentinel(GTermSentinels.Relay, out Sentinel sentinel))
                    return new RelayResult { Outcome = RelayOutcome.NotExecuted };

                JObject info = JObject.Parse(sentinel.Payload);
                if (!(info["ok"]?.Value<bool>() ?? false))
                    return new RelayResult { Outcome = RelayOutcome.Refused, Error = info["err"]?.ToString() ?? "the script reported a failure" };

                if (!File.Exists(relayDisk))
                    return RelayResult.Fail("The game ran the script but the relay file never appeared on disk (file.Write failed or the path did not resolve).");

                await using FileStream fs = new(relayDisk, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                int cap = maxBytes + 1;
                byte[] buffer = new byte[cap];
                int got = await fs.ReadAsync(buffer.AsMemory(0, cap), cancellationToken);

                bool truncated = got > maxBytes;
                int keep = truncated ? maxBytes : got;

                return new RelayResult
                {
                    Outcome = RelayOutcome.Ok,
                    Content = System.Text.Encoding.UTF8.GetString(buffer, 0, keep),
                    Truncated = truncated,
                };
            }
            catch (Exception ex)
            {
                return RelayResult.Fail($"Exception: {ex.Message}");
            }
            finally
            {
                TryDelete(relayDisk);
            }
        }

        /// <summary>
        /// Grabs a rectangle of the client's screen with render.Capture and relays it through data/,
        /// the same trick ReadGameFileAsync uses to dodge print()'s size cap. Deliberately not the
        /// engine's `jpeg` command: that one makes Steam save a copy into the user's screenshot
        /// library on every single call, and it cannot capture a sub-rectangle.
        /// </summary>
        public async Task<ScreenCaptureResult> CaptureScreenAsync(int x, int y, int width, int height, int quality, int? collectionWindowMs = null, CancellationToken cancellationToken = default)
        {
            if (!GmodInterop.TryGetGmodPath(out string gmodPath, false))
                return ScreenCaptureResult.Fail("Could not find Garry's Mod installation path");

            string nonce = Guid.NewGuid().ToString("N");
            string relayRel = $"gterm/shot_{nonce}.jpg";  // relative to data/
            string relayDir = Path.Combine(gmodPath, "garrysmod", "data", "gterm");
            string relayDisk = Path.Combine(relayDir, $"shot_{nonce}.jpg");

            SweepOrphans(relayDir, "shot_*.jpg");

            try
            {
                LuaScriptResult run = await RunScriptAsync(
                    BuildCaptureScreen(x, y, width, height, quality, relayRel), LuaRealm.Client,
                    [GTermSentinels.Shot], collectionWindowMs, cancellationToken);

                if (!run.Success)
                    return ScreenCaptureResult.Fail(run.Error ?? "Capture command failed");

                if (run.TryGetLuaError(out string luaError))
                    return new ScreenCaptureResult { Outcome = ScreenCaptureOutcome.NotCaptured, Error = $"Lua error in the capture script: {luaError}" };

                // The capture lands inside a PostRender hook, so a game that is not drawing frames
                // (minimised, paused at a loading screen) never emits the sentinel at all.
                if (!run.TryGetSentinel(GTermSentinels.Shot, out Sentinel sentinel))
                    return new ScreenCaptureResult { Outcome = ScreenCaptureOutcome.NotExecuted };

                JObject info = JObject.Parse(sentinel.Payload);
                int screenW = info["sw"]?.Value<int>() ?? 0;
                int screenH = info["sh"]?.Value<int>() ?? 0;
                int rectX = info["x"]?.Value<int>() ?? 0;
                int rectY = info["y"]?.Value<int>() ?? 0;
                int rectW = info["w"]?.Value<int>() ?? 0;
                int rectH = info["h"]?.Value<int>() ?? 0;
                bool clamped = info["clamped"]?.Value<bool>() ?? false;
                bool captured = info["ok"]?.Value<bool>() ?? false;

                if (!captured)
                {
                    return new ScreenCaptureResult
                    {
                        Outcome = ScreenCaptureOutcome.NotCaptured,
                        ScreenWidth = screenW,
                        ScreenHeight = screenH,
                        Error = info["err"]?.ToString() ?? "render.Capture returned no data",
                    };
                }

                if (!File.Exists(relayDisk))
                {
                    return new ScreenCaptureResult
                    {
                        Outcome = ScreenCaptureOutcome.NotCaptured,
                        ScreenWidth = screenW,
                        ScreenHeight = screenH,
                        Error = "The game captured the frame but could not relay it (file.Write failed or the relay path did not resolve on disk).",
                    };
                }

                return new ScreenCaptureResult
                {
                    Outcome = ScreenCaptureOutcome.Ok,
                    Jpeg = await ScreenshotFrame.ReadRelayAsync(relayDisk, rectW, rectH, cancellationToken),
                    ScreenWidth = screenW,
                    ScreenHeight = screenH,
                    RectX = rectX,
                    RectY = rectY,
                    RectWidth = rectW,
                    RectHeight = rectH,
                    Clamped = clamped,
                };
            }
            catch (Exception ex)
            {
                return ScreenCaptureResult.Fail($"Exception: {ex.Message}");
            }
            finally
            {
                TryDelete(relayDisk);
            }
        }

        private static bool LooksBinary(byte[] data, int length)
        {
            for (int i = 0; i < length; i++)
                if (data[i] == 0) return true;

            return false;
        }

        private async Task<LuaScriptResult> RunRemoteServerScriptAsync(
            string luaSource,
            IReadOnlyCollection<string> completionMarkers,
            int? collectionWindowMs,
            CancellationToken cancellationToken,
            IReadOnlyCollection<string>? earlyExitMarkers)
        {
            byte[] source = Encoding.UTF8.GetBytes(Guard(luaSource));
            if (source.Length > MaxRemoteScriptBytes)
                return Failed($"Server-realm Lua is {source.Length / 1024} KB; the remote transfer limit is {MaxRemoteScriptBytes / 1024} KB.");

            string encoded = Convert.ToBase64String(source);
            string nonce = Guid.NewGuid().ToString("N");
            // file.Write/file.Append reject unknown extensions in GMod's DATA path. Keep the
            // encoded transport payload in a permitted text file; it exists only on the game host.
            string remotePath = $"gterm/x{nonce}.txt";
            bool serverWillDeleteTransfer = false;

            try
            {
                int batchCount = (encoded.Length + RemoteScriptChunkChars * RemoteScriptChunksPerBatch - 1)
                    / (RemoteScriptChunkChars * RemoteScriptChunksPerBatch);
                int sentChars = 0;

                for (int batch = 0; batch < batchCount; batch++)
                {
                    StringBuilder frame = new();
                    int chunksThisBatch = Math.Min(RemoteScriptChunksPerBatch,
                        (encoded.Length - sentChars + RemoteScriptChunkChars - 1) / RemoteScriptChunkChars);

                    for (int chunkIndex = 0; chunkIndex < chunksThisBatch; chunkIndex++)
                    {
                        int count = Math.Min(RemoteScriptChunkChars, encoded.Length - sentChars);
                        string chunk = encoded.Substring(sentChars, count);
                        bool firstChunk = sentChars == 0;
                        if (firstChunk)
                            frame.Append("lua_run do file.CreateDir(\"gterm\") file.Write(")
                                .Append(GTermSentinels.LuaLiteral(remotePath)).Append(", ")
                                .Append(GTermSentinels.LuaLiteral(chunk)).AppendLine(") end");
                        else
                            frame.Append("lua_run file.Append(")
                                .Append(GTermSentinels.LuaLiteral(remotePath)).Append(", ")
                                .Append(GTermSentinels.LuaLiteral(chunk)).AppendLine(")");

                        sentChars += count;
                    }

                    string ackMarker = $"{GTermSentinels.TransferAck}_{nonce}_{batch}";
                    frame.Append("lua_run ").Append(GTermSentinels.LuaEmit(ackMarker,
                        $"tostring(file.Size({GTermSentinels.LuaLiteral(remotePath)}, \"DATA\"))"));

                    string frameText = frame.ToString();
                    bool commandTooLong = frameText.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
                        .Any(line => Encoding.UTF8.GetByteCount(line) > MaxRemoteConsoleCommandBytes);
                    if (Encoding.UTF8.GetByteCount(frameText) > MaxRemoteConsoleFrameBytes || commandTooLong)
                        return Failed("Server Lua upload frame exceeds the safe engine console limits.");

                    CommandResult upload = await this.Collector.ExecuteCommandAsync(
                        frameText,
                        customCollectionWindowMs: 1000,
                        completionMarkers: [ackMarker],
                        firstOutputGraceMs: 1500,
                        cancellationToken: cancellationToken,
                        logLabel: $"Uploading server Lua transfer {batch + 1}/{batchCount}");

                    if (!upload.Success)
                        return Failed(upload.Error ?? $"Server Lua upload batch {batch + 1} failed");

                    if (!upload.TryGetSentinel(ackMarker, out Sentinel ack)
                        || !long.TryParse(ack.Payload, out long remoteSize)
                        || remoteSize != sentChars)
                        return Failed($"Server Lua upload batch {batch + 1} was not acknowledged (expected {sentChars} encoded bytes).");
                }

                string command = $"lua_run {BuildRemoteScriptInvoker(remotePath)}";
                if (Encoding.UTF8.GetByteCount(command) > MaxRemoteConsoleCommandBytes)
                    return Failed("Server Lua execution command exceeds the safe engine command argument limit.");

                IReadOnlyCollection<string> completion = [.. completionMarkers, GTermSentinels.LuaErr];
                IReadOnlyCollection<string> earlyExit = [.. earlyExitMarkers ?? completionMarkers, GTermSentinels.LuaErr];
                CommandResult result = await this.Collector.ExecuteCommandAsync(
                    command,
                    collectionWindowMs,
                    earlyExit,
                    cancellationToken: cancellationToken,
                    logLabel: "Executing transferred server Lua");

                bool executed = result.Success && result.Sentinels.Any(s => completion.Contains(s.Marker));
                serverWillDeleteTransfer = executed;

                if (!result.Success)
                    return Failed(result.Error ?? "Server Lua execution command failed");

                return new LuaScriptResult
                {
                    Success = true,
                    Executed = executed,
                    FileName = Path.GetFileName(remotePath),
                    Realm = LuaRealm.Server,
                    Output = result.Output,
                    Sentinels = result.Sentinels,
                    CollectionDurationMs = result.CollectionDurationMs,
                };
            }
            catch (OperationCanceledException)
            {
                return Failed("Server Lua transfer was cancelled");
            }
            catch (Exception ex)
            {
                return Failed($"Exception during server Lua transfer: {ex.Message}");
            }
            finally
            {
                if (!serverWillDeleteTransfer)
                    await TryDeleteRemoteTransferAsync(remotePath);
            }
        }

        private async Task TryDeleteRemoteTransferAsync(string remotePath)
        {
            try
            {
                string marker = $"{GTermSentinels.TransferAck}_CLEAN_{Guid.NewGuid():N}";
                string command = $"lua_run do file.Delete({GTermSentinels.LuaLiteral(remotePath)}) "
                    + GTermSentinels.LuaEmit(marker, "\"deleted\"") + " end";
                await this.Collector.ExecuteCommandAsync(
                    command,
                    customCollectionWindowMs: 500,
                    completionMarkers: [marker],
                    firstOutputGraceMs: 500,
                    cancellationToken: CancellationToken.None,
                    logLabel: "Cleaning up incomplete server Lua transfer");
            }
            catch
            {
                // Best effort only; the next transfer uses a fresh nonce and never reads this file.
            }
        }

        private async Task<GameFileResult> ReadRemoteGameFileAsync(
            string path,
            string searchPath,
            int maxBytes,
            int? collectionWindowMs,
            CancellationToken cancellationToken)
        {
            string chunkMarker = $"{GTermSentinels.TransferChunk}_{Guid.NewGuid():N}";
            LuaScriptResult run = await RunScriptAsync(
                BuildRemoteReadGameFile(path, searchPath, maxBytes, chunkMarker), LuaRealm.Server,
                [GTermSentinels.GameFile], collectionWindowMs, cancellationToken);

            if (!run.Success)
                return GameFileResult.Fail(run.Error ?? "Read command failed");
            if (run.TryGetLuaError(out string luaError))
                return GameFileResult.Fail($"Lua error in the reader: {luaError}");
            if (!run.TryGetSentinel(GTermSentinels.GameFile, out Sentinel sentinel))
                return new GameFileResult { Outcome = GameFileOutcome.NotExecuted };

            try
            {
                JObject info = JObject.Parse(sentinel.Payload);
                if (!(info["read"]?.Value<bool>() ?? false))
                    return new GameFileResult { Outcome = GameFileOutcome.NotReadable };

                long size = info["size"]?.Value<long>() ?? 0;
                int encodedLength = info["encoded"]?.Value<int>() ?? 0;
                int transferredBytes = info["transferred"]?.Value<int>() ?? 0;
                long encodedLimit = ((Math.Max(0L, maxBytes) + 1 + 2) / 3) * 4;
                if (!TryDecodeRemotePayload(run.Sentinels, chunkMarker, encodedLength, encodedLimit, out byte[] data, out string error))
                    return GameFileResult.Fail($"The server read the file but its transfer was incomplete: {error}");
                if (data.Length != transferredBytes)
                    return GameFileResult.Fail("The server file transfer length did not match its acknowledgement.");

                int keep = Math.Min(Math.Max(maxBytes, 0), data.Length);
                bool truncated = size > maxBytes;
                bool binary = LooksBinary(data, keep);
                return new GameFileResult
                {
                    Outcome = GameFileOutcome.Ok,
                    Content = Encoding.UTF8.GetString(data, 0, keep),
                    Size = size,
                    Truncated = truncated,
                    LooksBinary = binary,
                };
            }
            catch (Exception ex)
            {
                return GameFileResult.Fail($"Could not decode the server file transfer: {ex.Message}");
            }
        }

        private async Task<RelayResult> RunWithRemoteRelayAsync(
            Func<string, string> buildLua,
            int maxBytes,
            int? collectionWindowMs,
            CancellationToken cancellationToken)
        {
            string nonce = Guid.NewGuid().ToString("N");
            string relayRel = $"gterm/relay_{nonce}.txt";
            string endMarker = $"XEND_{nonce}";
            string chunkMarker = $"{GTermSentinels.TransferChunk}_{nonce}";

            try
            {
                // Give the builder a return boundary. Lua's do/end blocks do not isolate return,
                // so a refusal return must leave this function and continue into relay readback.
                string source = "local function __gterm_build_relay_payload()\n" + buildLua(relayRel)
                    + "\nend\n__gterm_build_relay_payload()\n"
                    + BuildRemoteRelayReadback(relayRel, maxBytes, endMarker, chunkMarker);
                LuaScriptResult run = await RunScriptAsync(source, LuaRealm.Server, [endMarker], collectionWindowMs,
                    cancellationToken, earlyExitMarkers: [endMarker]);

                if (!run.Success)
                    return RelayResult.Fail(run.Error ?? "Relay command failed");
                if (run.TryGetLuaError(out string luaError))
                    return new RelayResult { Outcome = RelayOutcome.Refused, Error = $"Lua error: {luaError}" };
                if (!run.TryGetSentinel(GTermSentinels.Relay, out Sentinel relay))
                    return new RelayResult { Outcome = RelayOutcome.NotExecuted };

                JObject relayInfo = JObject.Parse(relay.Payload);
                if (!(relayInfo["ok"]?.Value<bool>() ?? false))
                    return new RelayResult
                    {
                        Outcome = RelayOutcome.Refused,
                        Error = relayInfo["err"]?.ToString() ?? "the script reported a failure",
                    };

                if (!run.TryGetSentinel(endMarker, out Sentinel end))
                    return RelayResult.Fail("The server wrote the relay file but did not return its payload chunks.");

                JObject transfer = JObject.Parse(end.Payload);
                if (!(transfer["ok"]?.Value<bool>() ?? false))
                    return RelayResult.Fail(transfer["err"]?.ToString() ?? "the server could not read the relay payload");

                int encodedLength = transfer["encoded"]?.Value<int>() ?? 0;
                int transferredBytes = transfer["transferred"]?.Value<int>() ?? 0;
                long size = transfer["size"]?.Value<long>() ?? 0;
                long encodedLimit = ((Math.Max(0L, maxBytes) + 1 + 2) / 3) * 4;
                if (!TryDecodeRemotePayload(run.Sentinels, chunkMarker, encodedLength, encodedLimit, out byte[] data, out string error))
                    return RelayResult.Fail($"The server relay transfer was incomplete: {error}");
                if (data.Length != transferredBytes)
                    return RelayResult.Fail("The server relay transfer length did not match its acknowledgement.");

                int keep = Math.Min(Math.Max(maxBytes, 0), data.Length);
                return new RelayResult
                {
                    Outcome = RelayOutcome.Ok,
                    Content = Encoding.UTF8.GetString(data, 0, keep),
                    Truncated = size > maxBytes,
                };
            }
            catch (Exception ex)
            {
                return RelayResult.Fail($"Exception: {ex.Message}");
            }
        }

        private static bool TryDecodeRemotePayload(
            IEnumerable<Sentinel> sentinels,
            string chunkMarker,
            int expectedEncodedLength,
            long maximumEncodedLength,
            out byte[] data,
            out string error)
        {
            data = [];
            error = string.Empty;
            if (expectedEncodedLength < 0)
            {
                error = "the server reported a negative payload size";
                return false;
            }
            if (expectedEncodedLength > maximumEncodedLength)
            {
                error = $"the server reported {expectedEncodedLength} encoded characters; the requested limit permits {maximumEncodedLength}";
                return false;
            }

            SortedDictionary<int, string> chunks = [];
            foreach (Sentinel sentinel in sentinels)
            {
                if (sentinel.Marker != chunkMarker) continue;
                int separator = sentinel.Payload.IndexOf(':');
                if (separator <= 0 || !int.TryParse(sentinel.Payload.AsSpan(0, separator), out int offset) || offset < 1)
                {
                    error = "a payload chunk had an invalid offset";
                    return false;
                }
                if (!chunks.TryAdd(offset, sentinel.Payload[(separator + 1)..]))
                {
                    error = $"payload offset {offset} was duplicated";
                    return false;
                }
            }

            StringBuilder encoded = new(expectedEncodedLength);
            int expectedOffset = 1;
            foreach ((int offset, string chunk) in chunks)
            {
                if (offset != expectedOffset)
                {
                    error = $"expected payload offset {expectedOffset}, received {offset}";
                    return false;
                }
                encoded.Append(chunk);
                expectedOffset += chunk.Length;
            }
            if (encoded.Length != expectedEncodedLength)
            {
                error = $"expected {expectedEncodedLength} encoded characters, received {encoded.Length}";
                return false;
            }

            try
            {
                data = Convert.FromBase64String(encoded.ToString());
                return true;
            }
            catch (FormatException ex)
            {
                error = $"payload was not valid Base64 ({ex.Message})";
                return false;
            }
        }

        private static string BuildRemoteScriptInvoker(string remotePath)
        {
            string path = GTermSentinels.LuaLiteral(remotePath);
            string syntaxError = "print(\"<<GTERM\"..\":LUAERR>>\"..f..\"<<END>>\")";
            return "local p=" + path
                + " local d=file.Read(p,\"DATA\") file.Delete(p)"
                + " local f=d and CompileString(util.Base64Decode(d),\"x\",false) or \"missing\""
                + " if isstring(f) then " + syntaxError + " else f() end";
        }

        private static void AppendRemotePayloadChunks(StringBuilder sb, string encodedVariable, string chunkMarker)
        {
            sb.Append("for __gterm_i = 1, #").Append(encodedVariable).Append(", ")
                .Append(RemotePayloadChunkChars).AppendLine(" do");
            sb.Append("  ").Append(GTermSentinels.LuaEmit(chunkMarker,
                $"tostring(__gterm_i) .. \":\" .. string.sub({encodedVariable}, __gterm_i, __gterm_i + {RemotePayloadChunkChars - 1})"))
                .AppendLine();
            sb.AppendLine("end");
        }

        private static string BuildRemoteReadGameFile(string path, string searchPath, int maxBytes, string chunkMarker)
        {
            StringBuilder sb = new();
            sb.Append("local __gterm_path = ").AppendLine(GTermSentinels.LuaLiteral(path));
            sb.Append("local __gterm_search = ").AppendLine(GTermSentinels.LuaLiteral(searchPath));
            sb.AppendLine("local __gterm_data = file.Read(__gterm_path, __gterm_search)");
            sb.AppendLine("if not isstring(__gterm_data) then");
            sb.AppendLine($"  {GTermSentinels.LuaEmit(GTermSentinels.GameFile, "util.TableToJSON({read=false})")}");
            sb.AppendLine("else");
            sb.AppendLine("  local __gterm_size = #__gterm_data");
            sb.Append("  local __gterm_payload = string.sub(__gterm_data, 1, ").Append(Math.Max(maxBytes, 0) + 1).AppendLine(")");
            sb.AppendLine("  local __gterm_encoded = string.gsub(util.Base64Encode(__gterm_payload), \"%s\", \"\")");
            sb.Append("  ");
            StringBuilder chunks = new();
            AppendRemotePayloadChunks(chunks, "__gterm_encoded", chunkMarker);
            sb.Append(chunks.ToString().Replace(Environment.NewLine, Environment.NewLine + "  ", StringComparison.Ordinal).TrimEnd());
            sb.AppendLine();
            sb.AppendLine($"  {GTermSentinels.LuaEmit(GTermSentinels.GameFile, "util.TableToJSON({read=true, size=__gterm_size, encoded=#__gterm_encoded, transferred=#__gterm_payload})")}");
            sb.AppendLine("end");
            return sb.ToString();
        }

        private static string BuildRemoteRelayReadback(string relayPath, int maxBytes, string endMarker, string chunkMarker)
        {
            StringBuilder sb = new();
            sb.AppendLine("do");
            sb.Append("  local __gterm_relay = ").AppendLine(GTermSentinels.LuaLiteral(relayPath));
            sb.AppendLine("  local __gterm_data = file.Read(__gterm_relay, \"DATA\")");
            sb.AppendLine("  file.Delete(__gterm_relay)");
            sb.AppendLine("  if not isstring(__gterm_data) then");
            sb.AppendLine($"    {GTermSentinels.LuaEmit(endMarker, "util.TableToJSON({ok=false, err=\"relay file could not be read\"})")}");
            sb.AppendLine("  else");
            sb.Append("    local __gterm_payload = string.sub(__gterm_data, 1, ").Append(Math.Max(maxBytes, 0) + 1).AppendLine(")");
            sb.AppendLine("    local __gterm_encoded = string.gsub(util.Base64Encode(__gterm_payload), \"%s\", \"\")");
            StringBuilder chunks = new();
            AppendRemotePayloadChunks(chunks, "__gterm_encoded", chunkMarker);
            sb.Append(chunks.ToString().Replace(Environment.NewLine, Environment.NewLine + "    ", StringComparison.Ordinal).TrimEnd());
            sb.AppendLine();
            sb.AppendLine($"    {GTermSentinels.LuaEmit(endMarker, "util.TableToJSON({ok=true, size=#__gterm_data, encoded=#__gterm_encoded, transferred=#__gterm_payload})")}");
            sb.AppendLine("  end");
            sb.AppendLine("end");
            return sb.ToString();
        }

        private async Task<LuaScriptResult> RunScriptAsync(
            string luaSource,
            LuaRealm realm,
            IReadOnlyCollection<string> completionMarkers,
            int? collectionWindowMs,
            CancellationToken cancellationToken,
            IReadOnlyCollection<string>? earlyExitMarkers = null)
        {
            if (realm == LuaRealm.Server)
                return await RunRemoteServerScriptAsync(luaSource, completionMarkers, collectionWindowMs, cancellationToken, earlyExitMarkers);

            if (!GmodInterop.TryGetGmodPath(out string gmodPath, false))
                return Failed("Could not find Garry's Mod installation path");

            string gtermDir = Path.Combine(gmodPath, "garrysmod", GTermLuaDir);
            string fileName = $"{Guid.NewGuid()}.lua";
            string filePath = Path.Combine(gtermDir, fileName);

            try
            {
                if (!Directory.Exists(gtermDir))
                {
                    LocalLogger.WriteLine($"Creating directory: {gtermDir}");
                    Directory.CreateDirectory(gtermDir);
                }

                SweepOrphans(gtermDir, "*.lua");

                LocalLogger.WriteLine($"Writing Lua script to: {filePath}");
                await File.WriteAllTextAsync(filePath, Guard(luaSource), cancellationToken);

                // lua_openscript runs in the server realm, lua_openscript_cl in the client realm.
                // Both resolve relative to garrysmod/lua/.
                string command = realm == LuaRealm.Server
                    ? $"lua_openscript {GTermLuaDir[4..]}/{fileName}"
                    : $"lua_openscript_cl {GTermLuaDir[4..]}/{fileName}";

                LocalLogger.WriteLine($"Executing command: {command}");

                // completionMarkers proves the script ran; earlyExitMarkers decides when to stop
                // collecting. They differ for execute_lua_code: it stops early on an error but, on
                // success, keeps listening for the full window so asynchronous prints are captured.
                IReadOnlyCollection<string> completion = [.. completionMarkers, GTermSentinels.LuaErr];
                IReadOnlyCollection<string> earlyExit = [.. earlyExitMarkers ?? completionMarkers, GTermSentinels.LuaErr];

                CommandResult result = await this.Collector.ExecuteCommandAsync(
                    command, collectionWindowMs, earlyExit, cancellationToken: cancellationToken);

                bool executed = result.Success && result.Sentinels.Any(s => completion.Contains(s.Marker));

                // Only delete once a sentinel proves the script actually ran. The engine queues our
                // command into its global command buffer, so deleting eagerly can race a script that
                // has not executed yet. Orphans are swept on the next run instead.
                if (executed) TryDelete(filePath);

                if (!result.Success)
                    return Failed(result.Error ?? "Command execution failed");

                return new LuaScriptResult
                {
                    Success = true,
                    Executed = executed,
                    FileName = fileName,
                    Realm = realm,
                    Output = result.Output,
                    Sentinels = result.Sentinels,
                    CollectionDurationMs = result.CollectionDurationMs,
                };
            }
            catch (Exception ex)
            {
                TryDelete(filePath);
                return Failed($"Exception: {ex.Message}");
            }
        }

        /// <summary>
        /// Wraps user code in a long string and compiles it, so a syntax error is reported rather
        /// than thrown, and a runtime error is caught separately. Deliberately avoids include():
        /// include() only loads local client files when sv_allowcslua is 1.
        /// </summary>
        private static string BuildRunner(string luaCode)
        {
            string eq = GTermSentinels.LongBracketLevel(luaCode);

            StringBuilder sb = new();
            sb.Append("local __src = [").Append(eq).AppendLine("[");
            sb.AppendLine(luaCode);
            sb.Append(']').Append(eq).AppendLine("]");
            sb.AppendLine("local __f = CompileString(__src, \"gterm_body\", false)");
            sb.AppendLine($"if isstring(__f) then {EmitError("\"syntax: \" .. __f")} return end");
            sb.AppendLine($"local __ok, __err = xpcall(__f, {TracebackFn})");
            sb.AppendLine($"if __ok then {GTermSentinels.LuaEmit(GTermSentinels.LuaOk, "\"ok\"")}");
            sb.AppendLine($"else {EmitError("__err")} end");

            return sb.ToString();
        }

        private static string Guard(string luaSource)
        {
            StringBuilder sb = new();
            sb.AppendLine(TracebackHandler);
            sb.AppendLine("local __gterm_ok, __gterm_err = xpcall(function()");
            sb.AppendLine(luaSource);
            sb.AppendLine($"end, {TracebackFn})");
            sb.AppendLine($"if not __gterm_ok then {EmitError("__gterm_err")} end");

            return sb.ToString();
        }

        private static string BuildValidator(string luaCode)
        {
            string eq = GTermSentinels.LongBracketLevel(luaCode);

            StringBuilder sb = new();
            sb.Append("local __src = [").Append(eq).AppendLine("[");
            sb.AppendLine(luaCode);
            sb.Append(']').Append(eq).AppendLine("]");
            sb.AppendLine("local __f = CompileString(__src, \"gterm_validate\", false)");
            sb.AppendLine($"if isstring(__f) then {GTermSentinels.LuaEmit(GTermSentinels.SyntaxErr, "__f")}");
            sb.AppendLine($"else {GTermSentinels.LuaEmit(GTermSentinels.SyntaxOk, "\"ok\"")} end");

            return sb.ToString();
        }

        private static string BuildFileCheck(string path)
        {
            // "GAME" searches all mounted content (addons, GMAs, mounted games); "LUA" resolves to
            // the Lua search path of whichever realm this runs in. They can disagree, so report both.
            const string payload =
                "util.TableToJSON({" +
                "path=__p," +
                "game_exists=file.Exists(__p, \"GAME\")," +
                "game_size=file.Size(__p, \"GAME\")," +
                "game_isdir=file.IsDir(__p, \"GAME\")," +
                "lua_exists=file.Exists(__p, \"LUA\")," +
                "lua_size=file.Size(__p, \"LUA\")," +
                "lua_isdir=file.IsDir(__p, \"LUA\")" +
                "})";

            StringBuilder sb = new();
            sb.Append("local __p = ").AppendLine(GTermSentinels.LuaLiteral(path));
            sb.AppendLine(GTermSentinels.LuaEmit(GTermSentinels.File, payload));

            return sb.ToString();
        }

        private static string BuildReadGameFile(string path, string searchPath, string relayRel)
        {
            StringBuilder sb = new();
            sb.Append("local __p = ").AppendLine(GTermSentinels.LuaLiteral(path));
            sb.Append("local __sp = ").AppendLine(GTermSentinels.LuaLiteral(searchPath));
            sb.AppendLine("local __d = file.Read(__p, __sp)");
            sb.AppendLine("if __d == nil then");
            sb.AppendLine($"  {GTermSentinels.LuaEmit(GTermSentinels.GameFile, "util.TableToJSON({read=false})")}");
            sb.AppendLine("else");
            sb.AppendLine("  file.CreateDir(\"gterm\")");
            sb.Append("  local __w = file.Write(").Append(GTermSentinels.LuaLiteral(relayRel)).AppendLine(", __d)");
            sb.AppendLine($"  {GTermSentinels.LuaEmit(GTermSentinels.GameFile, "util.TableToJSON({read=true, wrote=__w == true, size=#__d})")}");
            sb.AppendLine("end");

            return sb.ToString();
        }

        /// <summary>
        /// render.Capture only works inside a rendering pass, so the grab is deferred to a one-shot
        /// PostRender hook, late enough that HUD, vgui and viewmodels are all in the frame.
        /// The rectangle is clamped HERE rather than in C# because an out-of-bounds rect makes
        /// render.Capture hand back nil through a *successful* pcall, which would look like a
        /// mystery failure. Clamping in the game is also what lets us report the real ScrW()/ScrH().
        /// A width or height of 0 means "the whole screen".
        /// </summary>
        private static string BuildCaptureScreen(int x, int y, int width, int height, int quality, string relayRel)
        {
            const string payload =
                "util.TableToJSON({" +
                "sw=__sw, sh=__sh," +
                "x=__x, y=__y, w=__w, h=__h," +
                "clamped=__clamped," +
                "ok=__data ~= nil," +
                "err=__err" +
                "})";

            StringBuilder sb = new();
            sb.AppendLine($"local __hook = \"gterm_cap_{Guid.NewGuid():N}\"");
            sb.AppendLine($"local __rx, __ry, __rw, __rh, __q = {x}, {y}, {width}, {height}, {quality}");
            sb.AppendLine("hook.Add(\"PostRender\", __hook, function()");
            sb.AppendLine("  hook.Remove(\"PostRender\", __hook)");
            sb.AppendLine("  local __hok, __herr = xpcall(function()");
            sb.AppendLine("  local __sw, __sh = ScrW(), ScrH()");
            sb.AppendLine("  local __w0 = __rw > 0 and __rw or __sw");
            sb.AppendLine("  local __h0 = __rh > 0 and __rh or __sh");
            sb.AppendLine("  local __x = math.Clamp(math.floor(__rx), 0, math.max(__sw - 1, 0))");
            sb.AppendLine("  local __y = math.Clamp(math.floor(__ry), 0, math.max(__sh - 1, 0))");
            sb.AppendLine("  local __w = math.Clamp(math.floor(__w0), 1, __sw - __x)");
            sb.AppendLine("  local __h = math.Clamp(math.floor(__h0), 1, __sh - __y)");
            sb.AppendLine("  local __clamped = __x ~= __rx or __y ~= __ry or __w ~= __w0 or __h ~= __h0");
            sb.AppendLine("  local __ok, __data = pcall(render.Capture, {");
            sb.AppendLine("    format = \"jpeg\", x = __x, y = __y, w = __w, h = __h, quality = __q, alpha = false");
            sb.AppendLine("  })");
            sb.AppendLine("  local __err = nil");
            sb.AppendLine("  if not __ok then __err = tostring(__data) __data = nil");
            sb.AppendLine("  elseif __data == nil then __err = \"render.Capture returned no data for that rectangle\" end");
            sb.AppendLine("  if __data ~= nil then");
            sb.AppendLine("    file.CreateDir(\"gterm\")");
            sb.Append("    file.Write(").Append(GTermSentinels.LuaLiteral(relayRel)).AppendLine(", __data)");
            sb.AppendLine("  end");
            sb.AppendLine($"  {GTermSentinels.LuaEmit(GTermSentinels.Shot, payload)}");
            sb.AppendLine($"  end, {TracebackFn})");
            sb.AppendLine($"  if not __hok then {EmitError("__herr")} end");
            sb.AppendLine("end)");

            return sb.ToString();
        }

        private static void SweepOrphans(string dir, string pattern)
        {
            try
            {
                if (!Directory.Exists(dir)) return;

                DateTime cutoff = DateTime.Now - OrphanAge;
                foreach (string orphan in Directory.EnumerateFiles(dir, pattern))
                {
                    if (File.GetLastWriteTime(orphan) < cutoff) TryDelete(orphan);
                }
            }
            catch (Exception ex)
            {
                LocalLogger.WriteLine($"Warning: failed to sweep {dir}: {ex.Message}");
            }
        }

        private static void TryDelete(string filePath)
        {
            try
            {
                if (File.Exists(filePath))
                {
                    LocalLogger.WriteLine($"Cleaning up: {filePath}");
                    File.Delete(filePath);
                }
            }
            catch (Exception ex)
            {
                LocalLogger.WriteLine($"Warning: Failed to delete temp file: {ex.Message}");
            }
        }

        private static LuaScriptResult Failed(string error) => new() { Success = false, Error = error };
    }

    internal class LuaScriptResult
    {
        /// <summary>The command was dispatched and the collector returned cleanly.</summary>
        public bool Success { get; set; }

        /// <summary>A completion sentinel came back, proving the script actually ran in the game.</summary>
        public bool Executed { get; set; }

        public string? FileName { get; set; }
        public LuaRealm Realm { get; set; }
        public List<OutputLine> Output { get; set; } = [];
        public List<Sentinel> Sentinels { get; set; } = [];
        public double CollectionDurationMs { get; set; }
        public string? Error { get; set; }

        internal bool TryGetSentinel(string marker, out Sentinel sentinel)
        {
            foreach (Sentinel s in this.Sentinels)
            {
                if (s.Marker == marker)
                {
                    sentinel = s;
                    return true;
                }
            }

            sentinel = default;
            return false;
        }

        internal bool TryGetLuaError(out string message)
        {
            message = string.Empty;
            if (!TryGetSentinel(GTermSentinels.LuaErr, out Sentinel sentinel)) return false;

            try
            {
                message = JObject.Parse(sentinel.Payload)["err"]?.ToString() ?? sentinel.Payload;
            }
            catch (Newtonsoft.Json.JsonException)
            {
                message = sentinel.Payload;
            }

            return true;
        }
    }
}
