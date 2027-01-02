using Familiar.Server.Auth;
using Familiar.Server.Infrastructure;

namespace Familiar.Server.Households;

/// <param name="Name">What the household's called.</param>
/// <param name="YourName">What it calls the person making it.</param>
public sealed record CreateHouseholdRequest(string? Name, string? YourName);

/// <param name="Name">The new name.</param>
public sealed record HouseholdNameRequest(string? Name);

/// <param name="Home">Whether the account asking is the home's, which its speakers belong to.</param>
public sealed record HouseholdHomeRequest(bool Home);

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

        group.MapPut("/me", async (HouseholdNameRequest request, HttpContext http, HouseholdStore store, CancellationToken ct) =>
        {
            var accountId = http.User.AccountId()!.Value;
            await store.RenameMeAsync(accountId, request.Name, ct);
            return await store.ViewAsync(accountId, ct);
        });

        group.MapPut("/home", async (HouseholdHomeRequest request, HttpContext http, HouseholdStore store, CancellationToken ct) =>
        {
            var accountId = http.User.AccountId()!.Value;
            await store.BeHomeAsync(accountId, request.Home, ct);
            return await store.ViewAsync(accountId, ct);
        });

        // Limited like signing in: it says whether a username exists.
        group.MapPost("/invitations", async (HouseholdInviteRequest request, HttpContext http, HouseholdStore store, CancellationToken ct) =>
        {
            var accountId = http.User.AccountId()!.Value;
            await store.InviteAsync(accountId, request.Username, ct);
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
