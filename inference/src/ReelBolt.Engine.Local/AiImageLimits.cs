using System.Globalization;

namespace ReelBolt.Engine.Local;

/// <summary>The largest picture an edit may send, decoded: ReelBolt cloud has a smaller body cap than the customer's own provider.</summary>
public static class AiImageLimits
{
    /// <summary>The largest source picture an own-key edit may send, measured on the original project file; a converted WebP is held to the same size.</summary>
    public const long OwnKeySourceBytes = 12L * 1024 * 1024;

    /// <summary>The largest source picture a cloud edit may send, measured on the picture actually sent, after any WebP conversion to PNG.</summary>
    public const long CloudSourceBytes = 3_096_576;
    public const long CloudBodyBytes = 4L * 1024 * 1024;
    public const long CloudBodyMargin = 1024;
    public const string SourceInvalidCode = "ai_image_source_invalid";
    public const string SourceTooLargeCode = "ai_image_source_too_large";
    public const string TooManyPixelsCode = "ai_image_source_too_many_pixels";
    public const string TooManyPixelsMessage = "This picture has too many pixels. Choose one of 40 megapixels or less.";
    public const string ConverterBusyCode = "ai_image_converter_busy";
    public const string ConverterBusyMessage = "The app is converting other pictures right now. Try again in a moment.";
    public const string SourceInvalidMessage = "Choose a PNG, JPEG or WebP picture from this project to edit.";

    public static long SourceBytesFor(string mode) => mode == AiModes.Cloud ? CloudSourceBytes : OwnKeySourceBytes;

    public static string TooLargeMessage(long limit) =>
        $"That picture is larger than {(limit / (1024.0 * 1024.0)).ToString("0.##", CultureInfo.InvariantCulture)} MB. Choose a smaller picture to edit.";
}
