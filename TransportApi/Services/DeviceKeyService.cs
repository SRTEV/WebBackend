using System.Security.Cryptography;
using System.Text;
using TransportApi.Models;

namespace TransportApi.Services
{
    // Klucz urządzenia (pojazdu) do dwustronnego uwierzytelniania telemetrii za pomocą HMAC-SHA256.
    //
    //  * klucz pojazdu = HMAC-SHA256(seed, "ID:wersja"); seed zna wyłącznie serwer (DeviceKey:Seed, w .env: DeviceKey__Seed),
    //  * w bazie przechowywany jest tylko skrót SHA-256 klucza (Device_key_hash) i jego wersja (Key_version), nigdy sam klucz,
    //  * pojazd podpisuje treść żądania: X-Signature = Base64(HMAC-SHA256(klucz, treść)),
    //  * serwer podpisuje treść odpowiedzi tym samym kluczem: X-Server-Signature = Base64(HMAC-SHA256(klucz, treść)).
    //
    // Klucz wyprowadzany jest z ID (a nie z kodu QR), więc edycja pojazdu, także zmiana QR, nie unieważnia klucza.
    // Nowy klucz (wersja + 1) unieważnia poprzedni; wyzerowanie skrótu odłącza pojazd.
    public class DeviceKeyService
    {
        public const string SignatureHeader = "X-Signature";
        public const string ServerSignatureHeader = "X-Server-Signature";
        public const string SeedConfigKey = "DeviceKey:Seed";

        private readonly byte[] _seed;

        public DeviceKeyService(IConfiguration configuration)
        {
            var seed = configuration[SeedConfigKey];
            if (string.IsNullOrWhiteSpace(seed) || seed.Length < 32)
            {
                throw new InvalidOperationException(
                    "DeviceKey:Seed is not configured or is shorter than 32 characters. " +
                    "Add DeviceKey__Seed=<openssl rand -hex 32> to the .env file.");
            }

            _seed = Encoding.UTF8.GetBytes(seed);
        }

        public byte[] DeriveKey(int vehicleId, int keyVersion) =>
            HMACSHA256.HashData(_seed, Encoding.UTF8.GetBytes($"{vehicleId}:{keyVersion}"));

        public static string Hash(byte[] key) =>
            Convert.ToHexString(SHA256.HashData(key)).ToLowerInvariant();

        public static string Sign(byte[] key, byte[] data) =>
            Convert.ToBase64String(HMACSHA256.HashData(key, data));

        public static bool Verify(byte[] key, byte[] data, string? signature)
        {
            if (string.IsNullOrWhiteSpace(signature))
            {
                return false;
            }

            byte[] provided;
            try
            {
                provided = Convert.FromBase64String(signature);
            }
            catch (FormatException)
            {
                return false;
            }

            // Porównanie w stałym czasie, aby nie ujawniać podpisu przez pomiar czasu odpowiedzi
            return CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(key, data), provided);
        }

        // Generuje nowy klucz (kolejna wersja) i zapisuje w pojeździe wyłącznie jego skrót.
        // Zwrócony klucz należy pokazać administratorowi jednorazowo; serwer go nie przechowuje.
        public byte[] IssueKey(Vehicle vehicle)
        {
            vehicle.KeyVersion += 1;
            var key = DeriveKey(vehicle.Id, vehicle.KeyVersion);
            vehicle.DeviceKeyHash = Hash(key);
            return key;
        }

        // Klucz zarejestrowanego pojazdu albo null, gdy pojazd nie ma klucza lub klucz został odwołany.
        public byte[]? GetActiveKey(Vehicle vehicle)
        {
            if (string.IsNullOrEmpty(vehicle.DeviceKeyHash) || vehicle.KeyVersion <= 0)
            {
                return null;
            }

            var key = DeriveKey(vehicle.Id, vehicle.KeyVersion);
            var expectedHash = Encoding.ASCII.GetBytes(Hash(key));
            var storedHash = Encoding.ASCII.GetBytes(vehicle.DeviceKeyHash);

            return CryptographicOperations.FixedTimeEquals(expectedHash, storedHash) ? key : null;
        }
    }
}
