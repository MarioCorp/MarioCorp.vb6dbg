using System.Buffers;
using System.Text;
using System.Text.Json;

namespace Vb6Debugger.Dap;

/// <summary>
/// Minimal DAP (Debug Adapter Protocol) message framing and envelope types.
///
/// DAP uses the same JSON-RPC-ish framing as LSP:
///   67|Content-Length: {n}\r\n\r\n{json payload of n bytes}
/// That framing is deliberately different from StreamJsonRpc's, so we
/// implement it here rather than pulling in an RPC stack.
/// </summary>
public static class DapFraming
{
    /// <summary>Reads one framed JSON message (string content) from the stream.</summary>
    public static string? ReadMessage(Stream stream)
    {
        // --- Headers ---
        int contentLength = -1;
        while (true)
        {
            string? line = ReadLine(stream);
            if (line == null) return null;                     // EOF
            if (line.Length == 0) break;                       // blank line ends headers
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            {
                int.TryParse(line.AsSpan("Content-Length:".Length).Trim(), out contentLength);
            }
            // Other headers (Content-Type) are ignored.
        }

        if (contentLength <= 0) return null;
        int max = 64 * 1024 * 1024;
        if (contentLength > max) throw new InvalidDataException($"Message too large: {contentLength}");

        // --- Body ---
        var buffer = ArrayPool<byte>.Shared.Rent(contentLength);
        try
        {
            int read = 0;
            while (read < contentLength)
            {
                int n = stream.Read(buffer, read, contentLength - read);
                if (n <= 0) throw new EndOfStreamException("truncated DAP message body");
                read += n;
            }
            return Encoding.UTF8.GetString(buffer, 0, contentLength);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Writes one framed JSON message to the stream.</summary>
    public static void WriteMessage(Stream stream, string json)
    {
        byte[] body = Encoding.UTF8.GetBytes(json);
        byte[] header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
        stream.Write(header, 0, header.Length);
        stream.Write(body, 0, body.Length);
        stream.Flush();
    }

    private static string? ReadLine(Stream stream)
    {
        var sb = new StringBuilder();
        int prev = -1;
        while (true)
        {
            int b = stream.ReadByte();
            if (b < 0)
            {
                if (sb.Length == 0) return null;
                break;
            }
            if (b == '\n')
            {
                if (prev == '\r') sb.Length--;
                break;
            }
            sb.Append((char)b);
            prev = b;
        }
        return sb.ToString();
    }
}

/// <summary>Base class for all DAP payloads (parsed with System.Text.Json).</summary>
public class DapMessage
{
    public string? type { get; set; }       // "request" | "response" | "event"
    public long? seq { get; set; }
    public string? command { get; set; }    // requests
    public JsonElement? arguments { get; set; }
    public int? request_seq { get; set; }   // responses
    public bool? success { get; set; }
    public string? @event { get; set; }     // events
    public JsonElement? body { get; set; }
}

/// <summary>Well-known DAP event/method names (no strings lost).</summary>
public static class Dap
{
    public const string Initialize = "initialize";
    public const string Launch = "launch";
    public const string Attach = "attach";
    public const string ConfigurationDone = "configurationDone";
    public const string Disconnect = "disconnect";
    public const string SetBreakPoints = "setBreakpoints";
    public const string SetFunctionBreakpoints = "setFunctionBreakpoints";
    public const string Threads = "threads";
    public const string StackTrace = "stackTrace";
    public const string Scopes = "scopes";
    public const string Variables = "variables";
    public const string Evaluate = "evaluate";
    public const string ContinueValue = "continue";
    public const string Next = "next";
    public const string StepIn = "stepIn";
    public const string StepOut = "stepOut";
    public const string Pause = "pause";
    public const string Vb6Status = "vb6/status";
    public const string Vb6Continue = "vb6/continue";
    public const string Vb6Stop = "vb6/stop";
    public const string Vb6Terminate = "vb6/terminate";
    public const string Vb6Stack = "vb6/stack";
    public const string Vb6Scopes = "vb6/scopes";
    public const string Vb6Variables = "vb6/variables";
    public const string Vb6Evaluate = "vb6/evaluate";
    public const string Vb6Snapshot = "vb6/snapshot";
    public const string Vb6ReadMemory = "vb6/readMemory";
    public const string Vb6Doctor = "vb6/doctor";
    public const string Vb6Traces = "vb6/traces";
    public const string SetExceptionBreakpoints = "setExceptionBreakpoints";
    public const string SetAddressBreakpoints = "vb6/setAddressBreakpoints";

    public const string Initialized = "initialized";
    public const string Stopped = "stopped";
    public const string Continued = "continued";
    public const string Breakpoint = "breakpoint";
    public const string Terminated = "terminated";
    public const string Exited = "exited";
    public const string Output = "output";
    public const string Thread = "thread";

    public const string ReasonBreakpoint = "breakpoint";
    public const string ReasonStep = "step";
    public const string ReasonPause = "pause";
}