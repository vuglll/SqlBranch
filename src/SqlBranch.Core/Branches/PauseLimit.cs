using System.Globalization;
using SqlBranch.Core.Configuration;
using SqlBranch.Core.Pools;

namespace SqlBranch.Core.Branches;

/// <summary>
/// The copy limit of a pause (design D2): the longest the engine waits for the files after <c>ALTER DATABASE</c> has
/// returned. It is not an absolute maximum of the pause, because a trigger or event notification can hold that statement back.
/// </summary>
internal static class PauseLimit
{
    private const long CopyBytesPerSecond = 10L << 20;
    private static readonly TimeSpan Thin = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CopyMinimum = TimeSpan.FromSeconds(60);


    /// <summary>The longest limit <c>sp_getapplock</c> can take in whole seconds; reached above about 20 TiB.</summary>
    internal static readonly TimeSpan Maximum = TimeSpan.FromSeconds(int.MaxValue / 1000);

    internal static TimeSpan For(CloneMode mode, long totalBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(totalBytes);
        if (mode == CloneMode.Thin)
        {
            return Thin;
        }

        // Rounded up, so a part of a second still counts.
        var seconds = TimeSpan.FromSeconds(totalBytes / CopyBytesPerSecond + (totalBytes % CopyBytesPerSecond == 0 ? 0 : 1));
        return seconds > Maximum ? Maximum : seconds > CopyMinimum ? seconds : CopyMinimum;
    }

    internal static string Message(CloneMode mode, long totalBytes, TimeSpan limit, string branch)
    {
        var message = string.Create(CultureInfo.InvariantCulture,
            $"Copying {new ByteSize(totalBytes).ToBinary()} took longer than the copy limit of {(long)limit.TotalSeconds} s, so the copy was discarded and writes to branch {branch} go on.");
        return mode == CloneMode.Copy ? message + " On a thin pool this takes seconds." : message;
    }
}
