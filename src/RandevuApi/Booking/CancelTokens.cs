using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace RandevuApi.Booking;

/// <summary>
/// The customer cancels with a token instead of an account. It is derived from the appointment id, so it does not
/// have to be stored, and a repeated booking request can be answered with the same token.
/// </summary>
public class CancelTokens(string key)
{
    private readonly byte[] _key = Encoding.UTF8.GetBytes(key);

    public string For(Guid appointmentId) =>
        Base64Url.EncodeToString(HMACSHA256.HashData(_key, appointmentId.ToByteArray()));

    public bool Matches(Guid appointmentId, string? token) =>
        token is not null
        && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(For(appointmentId)),
            Encoding.UTF8.GetBytes(token));
}
