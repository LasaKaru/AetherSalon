using AetherSalon.Application.Abstractions;
using Windows.Security.Credentials.UI;

namespace AetherSalon.Desktop.Services;

/// <summary>Fingerprint / face / device PIN through Windows Hello. Falls back gracefully when unavailable.</summary>
public sealed class WindowsHelloAuthenticator : IBiometricAuthenticator
{
    public async Task<bool> IsAvailableAsync()
    {
        try
        {
            return await UserConsentVerifier.CheckAvailabilityAsync() == UserConsentVerifierAvailability.Available;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> VerifyAsync(string reason)
    {
        try
        {
            return await UserConsentVerifier.RequestVerificationAsync(reason) == UserConsentVerificationResult.Verified;
        }
        catch
        {
            return false;
        }
    }
}
