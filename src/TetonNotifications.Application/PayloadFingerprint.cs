using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace TetonNotifications.Application;

public static class PayloadFingerprint
{
    public static string Compute(NotifyCommand command)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(hash, command.RecipientUserId);
        Append(hash, command.Title);
        Append(hash, command.Body);
        Append(hash, command.Priority.ToString().ToLowerInvariant());
        Append(hash, command.OccurredAt.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static void Append(IncrementalHash hash, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        Span<byte> length = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
        hash.AppendData(length);
        hash.AppendData(bytes);
    }
}
