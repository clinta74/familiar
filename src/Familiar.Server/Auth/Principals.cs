using System.Security.Claims;
using Familiar.Domain.Accounts;

namespace Familiar.Server.Auth;

/// <summary>The one place a principal is built, for cookies, the revalidator and device tokens alike.</summary>
public static class Principals
{
    /// <summary>Present on principals authenticated by a device token; the token's id.</summary>
    public const string DeviceClaim = "familiar:device";

    /// <summary>Present when that device is a speaker in a room; its id. It can do less (SpeakerEndpoints).</summary>
    public const string SpeakerClaim = "familiar:speaker";

    public static ClaimsPrincipal Build(Account account, string authenticationType, Guid? deviceId = null, Guid? speakerId = null)
    {
        List<Claim> claims =
        [
            new(ClaimTypes.NameIdentifier, account.Id.ToString()),
            new(ClaimTypes.Name, account.Username),
            new(ClaimTypes.Role, account.Role.ToString()),
        ];

        if (deviceId is { } id)
        {
            claims.Add(new Claim(DeviceClaim, id.ToString()));
        }

        if (speakerId is { } speaker)
        {
            claims.Add(new Claim(SpeakerClaim, speaker.ToString()));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType));
    }

    public static Guid? AccountId(this ClaimsPrincipal principal) =>
        Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    public static Guid? SpeakerId(this ClaimsPrincipal principal) =>
        Guid.TryParse(principal.FindFirstValue(SpeakerClaim), out var id) ? id : null;

    public static Guid? DeviceId(this ClaimsPrincipal principal) =>
        Guid.TryParse(principal.FindFirstValue(DeviceClaim), out var id) ? id : null;
}
