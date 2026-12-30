using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace HrProject.Api.Services;

internal static class LocalInitialPassword
{
    internal const string Prefix = "P@ssw0rdSiS";
    private const string Digits = "0123456789";

    internal static async Task<string> ReserveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        IConfiguration configuration, CancellationToken token)
    {
        // Keyed fingerprints let the database enforce uniqueness without storing recoverable suffixes.
        var signingKey = Encoding.UTF8.GetBytes(LocalJwtService.GetSigningKey(configuration));
        var reservationKey = HMACSHA256.HashData(signingKey, "hrm/local-initial-password-reservation/v1"u8);
        await using var command = new NpgsqlCommand("""
            INSERT INTO public.local_initial_password_reservations (fingerprint) VALUES (@fingerprint)
            ON CONFLICT DO NOTHING
            """, connection, transaction);
        var fingerprint = command.Parameters.Add("fingerprint", NpgsqlTypes.NpgsqlDbType.Bytea);
        for (var attempt = 0; attempt < 32; attempt++)
        {
            var suffix = RandomNumberGenerator.GetString(Digits, 4);
            fingerprint.Value = HMACSHA256.HashData(reservationKey, Encoding.ASCII.GetBytes(suffix));
            if (await command.ExecuteNonQueryAsync(token) == 1)
                return Prefix + suffix;
        }

        throw new InvalidOperationException("Could not reserve a unique initial password.");
    }
}
