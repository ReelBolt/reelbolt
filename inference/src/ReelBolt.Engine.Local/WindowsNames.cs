namespace ReelBolt.Engine.Local;

/// <summary>Refuses file names Windows treats as devices, streams or aliases, on every platform, so a project folder behaves the same everywhere.</summary>
public static class WindowsNames
{
    private static readonly HashSet<string> Devices = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "COM¹", "COM²", "COM³",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "LPT¹", "LPT²", "LPT³",
    };

    private static readonly System.Buffers.SearchValues<char> Forbidden = System.Buffers.SearchValues.Create("<>:\"/\\|?*");

    public static bool IsPortablePart(string part)
    {
        if (part.Length == 0 || part[^1] is '.' or ' ' || part.AsSpan().IndexOfAny(Forbidden) >= 0 || part.Any(char.IsControl))
        {
            return false;
        }

        return !IsReservedDevice(part);
    }

    /// <summary>True for a device name such as CON, NUL, COM1 or LPT1, alone or followed by an extension, which Windows opens as a device and not as a file.</summary>
    public static bool IsReservedDevice(string part)
    {
        var dot = part.IndexOf('.');
        var stem = (dot < 0 ? part : part[..dot]).TrimEnd(' ');
        return Devices.Contains(stem);
    }
}
