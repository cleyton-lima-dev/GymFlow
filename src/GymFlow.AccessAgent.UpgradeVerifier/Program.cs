using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

static class Program
{
    private const string Product = "Avelri.AccessAgent.Upgrade.v1";
    private const string Channel = "production";

    public static int Main(string[] args)
    {
        try
        {
            var trust = AppContext.BaseDirectory;
            var root = ReadBounded(Path.Combine(trust, "root.pub"), 32);
            var desktop = ReadBounded(Path.Combine(trust, "desktop-key.pub"), 32);
            if (desktop.Length != 32 || root.AsSpan().SequenceEqual(desktop))
                throw new InvalidDataException("Trust roles must have separate keys.");
            var policyPath = Path.Combine(trust, "policy.json");
            switch (args)
            {
                case ["inspect"]:
                    var policy = ReadPolicy(ReadBounded(policyPath, 32768), root, desktop);
                    Console.WriteLine(JsonSerializer.Serialize(new { policy.Version, policy.MinimumSequence }));
                    break;
                case ["approve", var manifestPath, var signaturePath]:
                    var current = ReadPolicy(ReadBounded(policyPath, 32768), root, desktop);
                    var approval = ReadRelease(current, ReadBounded(manifestPath, 4096), ReadBounded(signaturePath, 64));
                    Console.WriteLine(JsonSerializer.Serialize(approval));
                    break;
                case ["update-policy", var candidatePath]:
                    UpdatePolicy(policyPath, ReadBounded(candidatePath, 32768), root, desktop);
                    break;
                default:
                    throw new InvalidDataException("Unknown verifier command.");
            }

            return 0;
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or JsonException
            or ArgumentException or InvalidOperationException or FormatException)
        {
            // The error may contain untrusted paths or metadata.
            Console.Error.WriteLine("ACCESS_AGENT_APPROVAL=REJECTED");
            return 1;
        }
    }

    private static Policy ReadPolicy(byte[] envelope, byte[] root, byte[] desktop)
    {
        using var wrapper = JsonDocument.Parse(envelope);
        var signed = Fields(wrapper.RootElement, "payload", "signature");
        var bytes = Decode(signed["payload"], 16384);
        Verify(bytes, Decode(signed["signature"], 64), root);

        using var document = JsonDocument.Parse(bytes);
        var fields = Fields(document.RootElement, "product", "channel", "version", "minimumSequence", "baselines", "keys");
        CheckDomain(fields);
        var baselines = fields["baselines"].EnumerateArray().Select(value => Hex(value, 64)).ToArray();
        if (baselines.Length is 0 or > 64 || baselines.Distinct(StringComparer.Ordinal).Count() != baselines.Length)
            throw new InvalidDataException("Invalid baseline inventory hashes.");

        var keys = new Dictionary<string, Key>(StringComparer.Ordinal);
        foreach (var value in fields["keys"].EnumerateArray())
        {
            var record = Fields(value, "id", "publicKey", "revoked");
            var id = Id(record["id"]);
            var key = Decode(record["publicKey"], 32);
            if (key.Length != 32 || root.AsSpan().SequenceEqual(key) || desktop.AsSpan().SequenceEqual(key) ||
                !keys.TryAdd(id, new Key(key, record["revoked"].GetBoolean())))
                throw new InvalidDataException("Invalid release key.");
        }

        if (keys.Count is 0 or > 32 || keys.Values.Select(k => Convert.ToHexString(k.PublicKey)).Distinct().Count() != keys.Count)
            throw new InvalidDataException("Invalid release key set.");

        return new Policy(Positive(fields["version"]), Positive(fields["minimumSequence"]), baselines, keys);
    }

    private static Approval ReadRelease(Policy policy, byte[] payload, byte[] signature)
    {
        // The key set is small. Authenticate opaque bytes before parsing any release fields.
        var signer = policy.Keys.SingleOrDefault(entry => !entry.Value.Revoked &&
            IsValid(payload, signature, entry.Value.PublicKey));
        if (signer.Key is null)
            throw new InvalidDataException("No authorized release signature.");

        using var document = JsonDocument.Parse(payload);
        var fields = Fields(document.RootElement, "product", "channel", "keyId", "sequence", "sha256", "commit", "tree");
        CheckDomain(fields);
        var sequence = Positive(fields["sequence"]);
        if (Id(fields["keyId"]) != signer.Key || sequence < policy.MinimumSequence)
            throw new InvalidDataException("Signer or sequence not authorized.");

        return new Approval(sequence, Hex(fields["sha256"], 64), Hex(fields["commit"], 40),
            Hex(fields["tree"], 40), policy.Version, policy.Baselines);
    }

    private static void UpdatePolicy(string path, byte[] candidate, byte[] root, byte[] desktop)
    {
        var next = ReadPolicy(candidate, root, desktop);
        var installed = ReadBounded(path, 32768);
        var current = ReadPolicy(installed, root, desktop);
        if (installed.AsSpan().SequenceEqual(candidate))
            return;

        if (next.Version <= current.Version || next.MinimumSequence < current.MinimumSequence)
            throw new InvalidDataException("Policy version or sequence floor would regress.");

        foreach (var (id, oldKey) in current.Keys)
        {
            if (!next.Keys.TryGetValue(id, out var newKey) ||
                !oldKey.PublicKey.AsSpan().SequenceEqual(newKey.PublicKey) ||
                (oldKey.Revoked && !newKey.Revoked))
                throw new InvalidDataException("Keep key history and permanent revocations.");
        }

        var temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(candidate);
                stream.Flush(flushToDisk: true);
            }
            File.Replace(temporary, path, null);
        }
        finally { File.Delete(temporary); }
    }

    private static bool IsValid(byte[] bytes, byte[] signature, byte[] key)
    {
        if (signature.Length != 64 || key.Length != 32)
            return false;
        var verifier = new Ed25519Signer();
        verifier.Init(false, new Ed25519PublicKeyParameters(key, 0));
        verifier.BlockUpdate(bytes, 0, bytes.Length);
        return verifier.VerifySignature(signature);
    }

    private static void Verify(byte[] bytes, byte[] signature, byte[] key)
    {
        if (!IsValid(bytes, signature, key))
            throw new InvalidDataException("Invalid root signature.");
    }

    private static byte[] ReadBounded(string path, int maximum)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Unexpected reparse point.");
        using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is <= 0 || file.Length > maximum)
            throw new InvalidDataException("Unexpected input size.");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    private static Dictionary<string, JsonElement> Fields(JsonElement value, params string[] expected)
    {
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
        {
            if (!expected.Contains(property.Name, StringComparer.Ordinal) || !fields.TryAdd(property.Name, property.Value))
                throw new InvalidDataException("Unknown or duplicate field.");
        }
        if (fields.Count != expected.Length)
            throw new InvalidDataException("Missing field.");
        return fields;
    }

    private static void CheckDomain(Dictionary<string, JsonElement> fields)
    {
        if (fields["product"].GetString() != Product || fields["channel"].GetString() != Channel)
            throw new InvalidDataException("Invalid approval product or channel.");
    }

    private static byte[] Decode(JsonElement value, int maximum)
    {
        var bytes = Convert.FromBase64String(value.GetString() ?? "");
        if (bytes.Length is 0 || bytes.Length > maximum)
            throw new InvalidDataException("Invalid encoded evidence length.");
        return bytes;
    }

    private static int Positive(JsonElement value) =>
        value.TryGetInt32(out var result) && result > 0 ? result : throw new InvalidDataException("Invalid sequence.");

    private static string Hex(JsonElement value, int size)
    {
        var text = value.GetString();
        return text is not null && text.Length == size && text.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')
            ? text : throw new InvalidDataException("Invalid hexadecimal identity.");
    }

    private static string Id(JsonElement value)
    {
        var text = value.GetString();
        return text is not null && Regex.IsMatch(text, @"\A[A-Za-z0-9_-]{1,64}\z", RegexOptions.CultureInvariant)
            ? text : throw new InvalidDataException("Invalid key ID.");
    }

    private sealed record Key(byte[] PublicKey, bool Revoked);
    private sealed record Policy(int Version, int MinimumSequence, string[] Baselines, Dictionary<string, Key> Keys);
    private sealed record Approval(int Sequence, string PackageSha256, string SourceCommit, string SourceTree,
        int PolicyVersion, string[] Baselines);
}
