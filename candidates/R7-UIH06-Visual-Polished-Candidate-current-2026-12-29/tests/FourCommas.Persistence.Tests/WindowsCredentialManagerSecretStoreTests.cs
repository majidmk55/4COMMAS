using System.Security.Cryptography;
using FourCommas.Persistence.Security;

namespace FourCommas.Persistence.Tests;

public sealed class WindowsCredentialManagerSecretStoreTests
{
    [Fact]
    public void Synthetic_credentials_are_isolated_by_environment_and_can_be_removed()
    {
        if (!OperatingSystem.IsWindows()) return;

        var store = new WindowsCredentialManagerSecretStore();
        var name = $"p7-canary-{Guid.NewGuid():N}";
        var development = RandomNumberGenerator.GetBytes(32);
        var simulation = RandomNumberGenerator.GetBytes(32);
        byte[]? loadedDevelopment = null;
        byte[]? loadedSimulation = null;
        try
        {
            store.Put("development", name, development);
            store.Put("simulation", name, simulation);
            loadedDevelopment = store.Get("development", name);
            loadedSimulation = store.Get("simulation", name);

            Assert.NotNull(loadedDevelopment);
            Assert.NotNull(loadedSimulation);
            Assert.True(CryptographicOperations.FixedTimeEquals(development, loadedDevelopment));
            Assert.True(CryptographicOperations.FixedTimeEquals(simulation, loadedSimulation));
            Assert.False(CryptographicOperations.FixedTimeEquals(loadedDevelopment, loadedSimulation));
            Assert.True(store.Remove("development", name));
            Assert.True(store.Remove("simulation", name));
            Assert.Null(store.Get("development", name));
            Assert.Null(store.Get("simulation", name));
        }
        finally
        {
            if (loadedDevelopment is not null) CryptographicOperations.ZeroMemory(loadedDevelopment);
            if (loadedSimulation is not null) CryptographicOperations.ZeroMemory(loadedSimulation);
            CryptographicOperations.ZeroMemory(development);
            CryptographicOperations.ZeroMemory(simulation);
            _ = store.Remove("development", name);
            _ = store.Remove("simulation", name);
        }
    }
}
