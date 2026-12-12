using System.Text.Json.Nodes;

namespace ReelBolt.Engine.Host.Rpc;

internal static class RpcErrorCodes
{
    public const int ParseError = -32700;
    public const int InvalidRequest = -32600;
    public const int MethodNotFound = -32601;
    public const int InvalidParams = -32602;
    public const int InternalError = -32603;
    public const int EngineError = -32000;
    public const int Cancelled = -32800;
}

internal static class EngineErrorNames
{
    public const string ProtocolMismatch = "ENGINE_PROTOCOL_MISMATCH";
    public const string MethodNotAvailable = "ENGINE_METHOD_NOT_AVAILABLE";
    public const string MethodNotFound = "ENGINE_METHOD_NOT_FOUND";
    public const string InvalidParams = "ENGINE_INVALID_PARAMS";
    public const string DocumentInvalid = "DOCUMENT_INVALID";
    public const string OpsRefused = "ENGINE_OPS_REFUSED";
    public const string Cancelled = "ENGINE_CANCELLED";
    public const string Internal = "ENGINE_INTERNAL";
    public const string InvalidRequest = "ENGINE_INVALID_REQUEST";
    public const string ParseError = "ENGINE_PARSE_ERROR";
    public const string Busy = "ENGINE_BUSY";
    public const string NotInitialized = "ENGINE_NOT_INITIALIZED";
    public const string MediaFailed = "ENGINE_MEDIA_FAILED";
    public const string ScratchNotEmpty = "ENGINE_SCRATCH_NOT_EMPTY";
    public const string ScratchInUse = "ENGINE_SCRATCH_IN_USE";
    public const string ScratchMarkerInvalid = "ENGINE_SCRATCH_MARKER_INVALID";
    public const string ScratchLost = "ENGINE_SCRATCH_LOST";
    public const string ScratchParentUntrusted = "ENGINE_SCRATCH_PARENT_UNTRUSTED";
    public const string ContentBlocked = "CONTENT_BLOCKED";
    public const string ContentScreenUnavailable = "CONTENT_SCREEN_UNAVAILABLE";
    public const string RenderFailed = "RENDER_FAILED";
    public const string LutUnsupported = "LUT_UNSUPPORTED";
    public const string LutInvalid = "LUT_INVALID";
    public const string ClearanceUnsupported = "ENGINE_CLEARANCE_UNSUPPORTED";
    public const string ClearanceGrantRequired = "CLEARANCE_GRANT_REQUIRED";
    public const string ClearanceGrantInvalid = "CLEARANCE_GRANT_INVALID";
    public const string ClearanceGrantKeyUnavailable = "CLEARANCE_GRANT_KEY_UNAVAILABLE";
    public const string AlreadyInitialized = "ENGINE_ALREADY_INITIALIZED";
    public const string PlatformNotSupported = "ENGINE_PLATFORM_NOT_SUPPORTED";
}

internal sealed class RpcException(int code, string message, string dataCode, JsonObject? details = null) : Exception(message)
{
    public int Code { get; } = code;

    public string DataCode { get; } = dataCode;

    public JsonObject? Details { get; } = details;

    public static RpcException InvalidParams(string message) => new(RpcErrorCodes.InvalidParams, message, EngineErrorNames.InvalidParams);

    public JsonObject ToErrorObject()
    {
        var data = new JsonObject { ["code"] = DataCode };
        if (Details is not null)
        {
            foreach (var (key, value) in Details)
            {
                data[key] = value?.DeepClone();
            }
        }

        return new JsonObject { ["code"] = Code, ["message"] = Message, ["data"] = data };
    }
}

internal sealed class RpcRemoteException(int code, string message, string? dataCode) : Exception(message)
{
    public int Code { get; } = code;

    public string? DataCode { get; } = dataCode;
}
