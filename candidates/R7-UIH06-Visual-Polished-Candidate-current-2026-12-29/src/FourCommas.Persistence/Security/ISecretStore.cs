namespace FourCommas.Persistence.Security;

/// <summary>Stores opaque secret bytes in the current Windows user's credential vault.</summary>
public interface ISecretStore
{
    void Put(string environment, string name, ReadOnlySpan<byte> secret);
    byte[]? Get(string environment, string name);
    bool Remove(string environment, string name);
}
