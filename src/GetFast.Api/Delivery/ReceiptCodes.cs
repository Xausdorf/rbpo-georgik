using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace GetFast.Api.Delivery;

public sealed class ReceiptCodes
{
    private readonly byte[] key;

    public ReceiptCodes(IConfiguration config)
    {
        var secret = config["Delivery:Key"];
        if (string.IsNullOrWhiteSpace(secret) || Encoding.UTF8.GetByteCount(secret) < 32 ||
            secret == config["Jwt:SigningKey"])
            throw new InvalidOperationException("Delivery__Key должен быть отдельным случайным ключом не короче 32 байт.");
        key = Encoding.UTF8.GetBytes(secret);
    }

    private byte[] Mac(Guid id, string code) =>
        HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{id:N}:{code}"));

    public string Issue(Shipment shipment)
    {
        while (true)
        {
            var code = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6", CultureInfo.InvariantCulture);
            var mac = Mac(shipment.Id, code);
            if (shipment.CodeMac != null && CryptographicOperations.FixedTimeEquals(mac, shipment.CodeMac))
                continue;
            shipment.CodeMac = mac;
            return code;
        }
    }

    public bool Matches(Shipment shipment, string code) =>
        shipment.CodeMac != null && CryptographicOperations.FixedTimeEquals(Mac(shipment.Id, code), shipment.CodeMac);
}
