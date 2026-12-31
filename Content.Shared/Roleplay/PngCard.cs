// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Text;

namespace Content.Shared.Roleplay;

/// <summary>Finds character card JSON inside PNG text chunks. Safe on untrusted input, allocates only the result.</summary>
public static class PngCard
{
    private static readonly byte[] Magic = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public static bool IsPng(byte[] data)
    {
        if (data.Length < Magic.Length)
            return false;
        for (var i = 0; i < Magic.Length; i++)
        {
            if (data[i] != Magic[i])
                return false;
        }

        return true;
    }

    /// <summary>Returns UTF-8 JSON bytes. A V3 chunk ("ccv3") wins over the older "chara" one.</summary>
    public static byte[]? Extract(byte[] data)
    {
        if (!IsPng(data))
            return null;
        byte[]? legacy = null;
        long pos = Magic.Length;
        while (pos + 12 <= data.Length)
        {
            var at = (int) pos;
            var length = (long) data[at] << 24 | (long) data[at + 1] << 16 | (long) data[at + 2] << 8 | data[at + 3];
            if (length > int.MaxValue || pos + 12 + length > data.Length)
                break;
            var type = Encoding.ASCII.GetString(data, at + 4, 4);
            if (type == "tEXt" && TryRead(data, at + 8, (int) length, out var key, out var json))
            {
                if (key == "ccv3")
                    return json;
                if (key == "chara")
                    legacy = json;
            }

            if (type == "IEND")
                break;
            pos += 12 + length;
        }

        return legacy;
    }

    private static bool TryRead(byte[] data, int start, int length, out string key, out byte[] json)
    {
        key = "";
        json = [];
        var zero = -1;
        for (var i = 0; i < length && i < 80; i++)
        {
            if (data[start + i] != 0)
                continue;
            zero = i;
            break;
        }

        if (zero < 1)
            return false;
        key = Encoding.ASCII.GetString(data, start, zero).ToLowerInvariant();
        if (key != "ccv3" && key != "chara")
            return false;
        // The client sandbox has no FormatException, so nothing here may throw.
        var text = Encoding.ASCII.GetString(data, start + zero + 1, length - zero - 1);
        var buffer = new byte[text.Length / 4 * 3 + 3];
        if (!Convert.TryFromBase64String(text, buffer, out var written) || written == 0)
            return false;
        json = buffer[..written];
        return true;
    }
}
