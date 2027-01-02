using Familiar.Domain.Accounts;
using Familiar.Server.Auth;
using Familiar.Server.Infrastructure;
using Microsoft.AspNetCore.Identity;

namespace Familiar.Server.Households;

/// <param name="Name">What the household's called.</param>
/// <param name="YourName">What it calls the person making it.</param>
public sealed record CreateHouseholdRequest(string? Name, string? YourName);

/// <param name="Name">The new name.</param>
public sealed record HouseholdNameRequest(string? Name);

/// <param name="AccountId">Who in the household is to be the home's account, which its speakers belong to; null for none.</param>
public sealed record HouseholdHomeRequest(Guid? AccountId);

/// <summary>A new account for the home.</summary>
/// <param name="Name">What the household calls it ("Home").</param>
/// <param name="HomeAssistant">It uses the Home Assistant connection of whoever's asking.</param>
public sealed record CreateHomeAccountRequest(string? Name, bool HomeAssistant = false);

/// <param name="Username">Whose account to ask.</param>
public sealed record HouseholdInviteRequest(string? Username);

/// <summary>Households, for Settings: making one, asking people in, and leaving. Each change answers with how it is now.</summary>
public static class HouseholdEndpoints
{
    public static void MapHouseholdEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/household").RequireAuthorization()
            .AddEndpointFilter(async (context, next) =>
            {
                try
                {
                    return await next(context);
                }
                catch (HouseholdException exception)
                {
                    return AuthEndpoints.Error(StatusCodes.Status400BadRequest, exception.Message);
                }
            });

        group.MapGet("/", (HttpContext http, HouseholdStore store, CancellationToken ct) => store.ViewAsync(http.User.AccountId()!.Value, ct));

        group.MapPost("/", async (CreateHouseholdRequest request, HttpContext http, HouseholdStore store, CancellationToken ct) =>
        {
            var accountId = http.User.AccountId()!.Value;
            await store.CreateAsync(accountId, request.Name, request.YourName, ct);
            return await store.ViewAsync(accountId, ct);
        });

        group.MapPut("/", async (HouseholdNameRequest request, HttpContext http, HouseholdStore store, CancellationToken ct) =>
        {
            var accountId = http.User.AccountId()!.Value;
            await store.RenameAsync(accountId, request.Name, ct);
            return await store.ViewAsync(accountId, ct);
        });

        group.MapPut("/me", async (HouseholdNameRequest request, HttpContext http, HouseholdStore store, Shopping.ShoppingList shopping, CancellationToken ct) =>
        {
            var accountId = http.User.AccountId()!.Value;
            await store.RenameMeAsync(accountId, request.Name, ct);
            await shopping.PublishAsync(accountId, ct);
            return await store.ViewAsync(accountId, ct);
        });

        // The home's account is an admin's to make or choose: it's an account on the server, and it
        // gives everyone in the household a say over its speakers. In a browser, as all of that is.
        var home = group.MapGroup("/home").RequireAuthorization(Policies.Admin, Policies.Browser)
            .AddEndpointFilter(async (context, next) => await AdminEndpoints.CallerIsAdminAsync(context.HttpContext) ? await next(context) : Results.Forbid());
        home.MapPost("/", async (CreateHomeAccountRequest request, HttpContext http, HouseholdStore store, IPasswordHasher<Account> hasher, ILoggerFactory loggers, CancellationToken ct) =>
        {
            var accountId = http.User.AccountId()!.Value;
            var made = await store.CreateHomeAsync(accountId, request.Name, request.HomeAssistant, hasher.HashPassword, ct);
            loggers.CreateLogger(typeof(HouseholdEndpoints)).AdminCreatedUser(http.User.Identity?.Name ?? "?", made.Username, made.Role.ToString());
            return await store.ViewAsync(accountId, ct);
        });
        home.MapPut("/", async (HouseholdHomeRequest request, HttpContext http, HouseholdStore store, CancellationToken ct) =>
        {
            var accountId = http.User.AccountId()!.Value;
            await store.SetHomeAsync(accountId, request.AccountId, ct);
            return await store.ViewAsync(accountId, ct);
        });

        // Limited like signing in: it says whether a username exists.
        group.MapPost("/invitations", async (HouseholdInviteRequest request, HttpContext http, HouseholdStore store, InvitationNotices notices, CancellationToken ct) =>
        {
            var accountId = http.User.AccountId()!.Value;
            var (asked, invitation) = await store.InviteAsync(accountId, request.Username, ct);
            notices.Tell(asked, invitation);
            return await store.ViewAsync(accountId, ct);
        }).RequireRateLimiting(RateLimiting.Auth);

        group.MapPost("/invitations/{id:guid}/accept", async (Guid id, HouseholdNameRequest request, HttpContext http, HouseholdStore store, Shopping.ShoppingList shopping, CancellationToken ct) =>
        {
            var accountId = http.User.AccountId()!.Value;
            if (!await store.AcceptAsync(accountId, id, request.Name, ct))
            {
                return Results.NotFound();
            }

            // Theirs is the household's list now, wherever it's open.
            await shopping.PublishAsync(accountId, ct);
            return Results.Ok(await store.ViewAsync(accountId, ct));
        });

        group.MapDelete("/invitations/{id:guid}", async (Guid id, HttpContext http, HouseholdStore store, CancellationToken ct) =>
        {
            var accountId = http.User.AccountId()!.Value;
            return await store.WithdrawAsync(accountId, id, ct) ? Results.Ok(await store.ViewAsync(accountId, ct)) : Results.NotFound();
        });

        group.MapDelete("/members/{id:guid}", async (Guid id, HttpContext http, HouseholdStore store, Shopping.ShoppingList shopping, CancellationToken ct) =>
        {
            var accountId = http.User.AccountId()!.Value;
            if (!await store.RemoveAsync(accountId, id, ct))
            {
                return Results.NotFound();
            }

            // The household's list isn't theirs any more.
            await shopping.PublishAsync(id, ct);
            return Results.Ok(await store.ViewAsync(accountId, ct));
        });
    }
}
