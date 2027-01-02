using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Familiar.Domain.Accounts;
using Familiar.Domain.Familiars;
using Familiar.Domain.Hooks;
using Familiar.Domain.Households;
using Familiar.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Familiar.Server.Households;

/// <param name="AccountId">Who.</param>
/// <param name="Name">What the household calls them.</param>
/// <param name="JoinedAt">When they joined.</param>
/// <param name="You">It's the person asking.</param>
/// <param name="CanRemove">The person asking can take them out of it (themselves, or anyone if it's them who looks after it).</param>
/// <param name="Home">Theirs is the home's account, which its speakers belong to.</param>
/// <param name="Username">What they sign in with, which the name they go by may say nothing of.</param>
public sealed record HouseholdMemberView(
    Guid AccountId, string Name, DateTimeOffset JoinedAt, bool You, bool CanRemove, bool? Home = null, string? Username = null);

/// <param name="Id">The invitation.</param>
/// <param name="Username">Who was asked.</param>
/// <param name="InvitedBy">Who asked them.</param>
/// <param name="CreatedAt">When.</param>
public sealed record HouseholdInvitedView(Guid Id, string Username, string InvitedBy, DateTimeOffset CreatedAt);

/// <param name="Id">The household.</param>
/// <param name="Name">What it's called.</param>
/// <param name="Members">Who's in it, longest first.</param>
/// <param name="Invited">Who's been asked and hasn't answered.</param>
public sealed record HouseholdDetailView(Guid Id, string Name, IReadOnlyList<HouseholdMemberView> Members, IReadOnlyList<HouseholdInvitedView> Invited);

/// <summary>An invitation to join a household, as the person asked sees it.</summary>
/// <param name="Id">Answer with this.</param>
/// <param name="Household">What it's called.</param>
/// <param name="InvitedBy">Who asked.</param>
/// <param name="CreatedAt">When.</param>
public sealed record HouseholdInvitationView(Guid Id, string Household, string InvitedBy, DateTimeOffset CreatedAt);

/// <param name="Household">The one they're in, if any.</param>
/// <param name="Invitations">The ones they've been asked to join.</param>
/// <param name="SuggestedName">What to call them in one, to start from: their nickname, or their username.</param>
public sealed record HouseholdView(HouseholdDetailView? Household, IReadOnlyList<HouseholdInvitationView> Invitations, string SuggestedName);

/// <summary>Something couldn't be done, and why, to show.</summary>
public sealed class HouseholdException(string message) : Exception(message);

/// <param name="Id">The message, and the reply that says it.</param>
/// <param name="From">Who it's from.</param>
/// <param name="Text">What it says.</param>
/// <param name="SentAt">When it was sent.</param>
public sealed record WaitingMessage(Guid Id, string From, string Text, DateTimeOffset SentAt);

/// <summary>
/// Households and the messages between their members (BACKLOG item 46). Only this and the database:
/// saying a message in the recipient's conversation is <see cref="HouseholdDelivery"/>'s.
/// </summary>
public sealed partial class HouseholdStore(IDbContextFactory<FamiliarDbContext> db, TimeProvider clock)
{
    /// <summary>Who a message to all the others is to.</summary>
    public const string Everyone = "everyone";

    /// <summary>One person's most in an hour, each recipient counted: plenty for a family, not for a loop.</summary>
    public const int MaxPerHour = 60;

    /// <summary>A message that couldn't be said or shown for this long has missed its moment.</summary>
    internal static readonly TimeSpan Late = TimeSpan.FromDays(2);

    /// <summary>
    /// How long a message is kept here once it's in the recipient's conversation, which keeps it as it
    /// keeps everything else: as long as its words may still be in a prompt as someone else's.
    /// </summary>
    internal static readonly TimeSpan Kept = TimeSpan.FromDays(30);

    private readonly SemaphoreSlim _sent = new(0, 1);

    public async Task<HouseholdView> ViewAsync(Guid accountId, CancellationToken ct)
    {
        await using var context = await db.CreateDbContextAsync(ct);
        var invitations = await (
            from i in context.HouseholdInvitations.AsNoTracking()
            join h in context.Households on i.HouseholdId equals h.Id
            where i.AccountId == accountId
            orderby i.CreatedAt
            select new HouseholdInvitationView(i.Id, h.Name, i.InvitedBy, i.CreatedAt)).ToListAsync(ct);

        var me = await context.HouseholdMembers.AsNoTracking().FirstOrDefaultAsync(m => m.AccountId == accountId, ct);
        HouseholdDetailView? detail = null;
        if (me is not null)
        {
            var household = await context.Households.AsNoTracking().FirstAsync(h => h.Id == me.HouseholdId, ct);
            var members = await MembersOf(context, me.HouseholdId).ToListAsync(ct);
            var invited = await (
                from i in context.HouseholdInvitations.AsNoTracking()
                join a in context.Accounts on i.AccountId equals a.Id
                where i.HouseholdId == me.HouseholdId
                orderby i.CreatedAt
                select new HouseholdInvitedView(i.Id, a.Username, i.InvitedBy, i.CreatedAt)).ToListAsync(ct);
            var longest = (await LeaderAsync(context, members, household.HomeAccountId, ct)).AccountId == accountId;
            var ids = members.Select(m => m.AccountId).ToList();
            var usernames = await context.Accounts.Where(a => ids.Contains(a.Id)).ToDictionaryAsync(a => a.Id, a => a.Username, ct);
            detail = new HouseholdDetailView(
                household.Id, household.Name,
                [.. members.Select(m => new HouseholdMemberView(
                    m.AccountId, m.Name, m.JoinedAt, m.AccountId == accountId, longest || m.AccountId == accountId, m.AccountId == household.HomeAccountId,
                    usernames.GetValueOrDefault(m.AccountId)))],
                invited);
        }

        var username = await context.Accounts.Where(a => a.Id == accountId).Select(a => a.Username).FirstAsync(ct);
        var nickname = await context.FamiliarProfiles.Where(p => p.AccountId == accountId).Select(p => p.UserNickname).FirstOrDefaultAsync(ct);
        return new HouseholdView(detail, invitations, IsName(nickname?.Trim() ?? "") ? nickname!.Trim() : username.Length <= HouseholdMember.MaxName ? username : username[..HouseholdMember.MaxName]);
    }

    public async Task CreateAsync(Guid accountId, string? name, string? yourName, CancellationToken ct)
    {
        var household = new Household { Name = HouseholdName(name), CreatedAt = clock.GetUtcNow() };
        var member = new HouseholdMember { AccountId = accountId, HouseholdId = household.Id, Name = MemberName(yourName), JoinedAt = clock.GetUtcNow() };
        await using var context = await db.CreateDbContextAsync(ct);
        await NotInOneAsync(context, accountId, ct);
        context.Households.Add(household);
        context.HouseholdMembers.Add(member);
        await SaveAsync(context, "You're in a household already.", ct);
    }

    public async Task RenameAsync(Guid accountId, string? name, CancellationToken ct)
    {
        var wanted = HouseholdName(name);
        await using var context = await db.CreateDbContextAsync(ct);
        var me = await MemberAsync(context, accountId, ct);
        (await context.Households.FirstAsync(h => h.Id == me.HouseholdId, ct)).Name = wanted;
        await context.SaveChangesAsync(ct);
    }

    /// <summary>What the others call them.</summary>
    public async Task RenameMeAsync(Guid accountId, string? name, CancellationToken ct)
    {
        var wanted = MemberName(name);
        await using var context = await db.CreateDbContextAsync(ct);
        var me = await MemberAsync(context, accountId, ct);
        var before = me.Name;
        me.Name = wanted;
        await SaveAsync(context, Taken(wanted), ct);

        // What they'd put on the shared list and calendar said their old name, to them as well.
        await context.ShoppingItems.Where(i => i.HouseholdId == me.HouseholdId && i.AddedBy == before)
            .ExecuteUpdateAsync(i => i.SetProperty(x => x.AddedBy, wanted), ct);
        await context.HouseholdEvents.Where(e => e.HouseholdId == me.HouseholdId && e.AddedByAccountId == accountId)
            .ExecuteUpdateAsync(e => e.SetProperty(x => x.AddedBy, wanted), ct);
    }

    /// <summary>
    /// Makes the home's account: a new one, in the admin's household, that its speakers will belong
    /// to. Nobody has its password until an admin sets one, under Users, to sign in as it.
    /// </summary>
    /// <param name="accountId">The admin, who's in the household.</param>
    /// <param name="name">What the household calls it, which its username is made from.</param>
    /// <param name="homeAssistant">It uses the admin's Home Assistant connection too.</param>
    /// <param name="hash">Hashes a password.</param>
    /// <param name="ct">Cancels it.</param>
    public async Task<Account> CreateHomeAsync(Guid accountId, string? name, bool homeAssistant, Func<Account, string, string> hash, CancellationToken ct)
    {
        var called = MemberName(name);
        await using var context = await db.CreateDbContextAsync(ct);
        var me = await MemberAsync(context, accountId, ct);
        var household = await context.Households.FirstAsync(h => h.Id == me.HouseholdId, ct);
        if (household.HomeAccountId is { } already && await context.HouseholdMembers.AnyAsync(m => m.AccountId == already && m.HouseholdId == household.Id, ct))
        {
            throw new HouseholdException("The speakers have an account already.");
        }

        await RoomForOneAsync(context, household.Id, ct);
        var now = clock.GetUtcNow();
        var username = await UsernameForAsync(context, called, ct);

        // Never written to: nothing is sent by email here, and it has to have one of its own.
        var account = new Account { Username = username, Email = $"{username}@home.invalid", Role = AccountRole.User, CreatedAt = now };
        account.PasswordHash = hash(account, RandomNumberGenerator.GetHexString(64));
        context.Accounts.Add(account);
        context.HouseholdMembers.Add(new HouseholdMember { AccountId = account.Id, HouseholdId = household.Id, Name = called, JoinedAt = now });

        // It lives where the admin does, and can look up what they let theirs look up.
        var theirs = await context.FamiliarProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.AccountId == accountId, ct);
        context.FamiliarProfiles.Add(new FamiliarProfile
        {
            AccountId = account.Id,
            LookUps = theirs?.LookUps ?? false,
            HomePlace = theirs?.HomePlace,
            HomeLatitude = theirs?.HomeLatitude,
            HomeLongitude = theirs?.HomeLongitude,
            HomeCountryCode = theirs?.HomeCountryCode,
            HomeRegion = theirs?.HomeRegion,
            CreatedAt = now,
            UpdatedAt = now,
        });
        if (homeAssistant && await context.HomeAssistantLinks.AsNoTracking().FirstOrDefaultAsync(h => h.AccountId == accountId, ct) is { } link)
        {
            context.HomeAssistantLinks.Add(new HomeAssistantLink
            {
                AccountId = account.Id,
                ProtectedUrl = link.ProtectedUrl,
                ProtectedToken = link.ProtectedToken,
                DevicesJson = link.DevicesJson,
                CreatedAt = now,
                RefreshedAt = link.RefreshedAt,
            });
        }

        household.HomeAccountId = account.Id;
        await SaveAsync(context, Taken(called), ct);
        return account;
    }

    /// <summary>
    /// Makes one that's in the household already the home's, or has it have none. An admin's to do: it
    /// lets everyone in the household look after that account's speakers.
    /// </summary>
    public async Task SetHomeAsync(Guid accountId, Guid? homeId, CancellationToken ct)
    {
        await using var context = await db.CreateDbContextAsync(ct);
        var me = await MemberAsync(context, accountId, ct);
        if (homeId is { } id && !await context.HouseholdMembers.AnyAsync(m => m.AccountId == id && m.HouseholdId == me.HouseholdId, ct))
        {
            throw new HouseholdException("They're not in this household.");
        }

        await context.Households.Where(h => h.Id == me.HouseholdId).ExecuteUpdateAsync(h => h.SetProperty(x => x.HomeAccountId, homeId), ct);
    }

    /// <summary>"Household Computer" is household_computer, or household_computer_2 if that's taken.</summary>
    private static async Task<string> UsernameForAsync(FamiliarDbContext context, string name, CancellationToken ct)
    {
        const int Longest = 21;
        var plain = string.Concat(name.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : c is ' ' or '-' ? '_' : '\0').Where(c => c != '\0')).Trim('_');
        plain = plain.Length < 3 ? "home_account" : plain[..Math.Min(plain.Length, Longest)];
        for (var n = 1; ; n++)
        {
            var username = n == 1 ? plain : $"{plain}_{n}";
            if (!await context.Accounts.AnyAsync(a => a.Username == username || a.Email == username + "@home.invalid", ct))
            {
                return username;
            }
        }
    }

    /// <summary>Asks someone in. What to tell them, and who they are.</summary>
    public async Task<(Guid AccountId, HouseholdInvitationView Invitation)> InviteAsync(Guid accountId, string? username, CancellationToken ct)
    {
        var wanted = username?.Trim() ?? "";
        await using var context = await db.CreateDbContextAsync(ct);
        var me = await MemberAsync(context, accountId, ct);
        if (await context.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Username == wanted && !a.IsDisabled, ct) is not { } account)
        {
            throw new HouseholdException("There's no account with that username here. They need one of their own first.");
        }

        if (await context.HouseholdMembers.AsNoTracking().FirstOrDefaultAsync(m => m.AccountId == account.Id, ct) is { } member)
        {
            throw new HouseholdException(member.HouseholdId == me.HouseholdId ? "They're in this household already." : "They're in another household. They'd have to leave it first.");
        }

        await RoomForOneAsync(context, me.HouseholdId, ct);
        var invitation = new HouseholdInvitation
        {
            HouseholdId = me.HouseholdId,
            AccountId = account.Id,
            InvitedBy = me.Name,
            CreatedAt = clock.GetUtcNow(),
        };
        context.HouseholdInvitations.Add(invitation);
        await SaveAsync(context, "They've been asked already.", ct);
        var household = await context.Households.Where(h => h.Id == me.HouseholdId).Select(h => h.Name).FirstAsync(ct);
        return (account.Id, new HouseholdInvitationView(invitation.Id, household, me.Name, invitation.CreatedAt));
    }

    private static async Task RoomForOneAsync(FamiliarDbContext context, Guid householdId, CancellationToken ct)
    {
        if (await context.HouseholdMembers.CountAsync(m => m.HouseholdId == householdId, ct)
            + await context.HouseholdInvitations.CountAsync(i => i.HouseholdId == householdId, ct) >= Household.MaxMembers)
        {
            throw new HouseholdException($"A household can have {Household.MaxMembers} people.");
        }
    }

    /// <summary>Whether it's still there to be told of: not taken back, or answered, since.</summary>
    public async Task<bool> IsWaitingAsync(Guid invitationId, CancellationToken ct)
    {
        await using var context = await db.CreateDbContextAsync(ct);
        return await context.HouseholdInvitations.AnyAsync(i => i.Id == invitationId, ct);
    }

    /// <summary>They've heard of it.</summary>
    public async Task InvitationHeardAsync(Guid invitationId, CancellationToken ct)
    {
        DateTimeOffset? now = clock.GetUtcNow();
        await using var context = await db.CreateDbContextAsync(ct);
        await context.HouseholdInvitations.Where(i => i.Id == invitationId).ExecuteUpdateAsync(i => i.SetProperty(x => x.NotifiedAt, x => x.NotifiedAt ?? now), ct);
    }

    /// <summary>The invitations to show as notifications, as <see cref="ToNotifyAsync"/> does messages, until they're answered.</summary>
    public async Task<IReadOnlyList<HouseholdInvitationView>> InvitationsToNotifyAsync(Guid accountId, TimeSpan recent, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var since = now - recent;
        await using var context = await db.CreateDbContextAsync(ct);
        var found = await (
            from i in context.HouseholdInvitations
            join h in context.Households on i.HouseholdId equals h.Id
            where i.AccountId == accountId && (i.NotifiedAt == null || i.CreatedAt >= since)
            orderby i.CreatedAt
            select new { Invitation = i, h.Name }).ToListAsync(ct);
        foreach (var each in found)
        {
            each.Invitation.NotifiedAt ??= now;
        }

        await context.SaveChangesAsync(ct);
        return [.. found.Select(f => new HouseholdInvitationView(f.Invitation.Id, f.Name, f.Invitation.InvitedBy, f.Invitation.CreatedAt))];
    }

    /// <summary>The person asked says yes.</summary>
    public async Task<bool> AcceptAsync(Guid accountId, Guid invitationId, string? yourName, CancellationToken ct)
    {
        var name = MemberName(yourName);
        await using var context = await db.CreateDbContextAsync(ct);
        if (await context.HouseholdInvitations.FirstOrDefaultAsync(i => i.Id == invitationId && i.AccountId == accountId, ct) is not { } invitation)
        {
            return false;
        }

        await NotInOneAsync(context, accountId, ct);
        context.HouseholdMembers.Add(new HouseholdMember { AccountId = accountId, HouseholdId = invitation.HouseholdId, Name = name, JoinedAt = clock.GetUtcNow() });
        context.HouseholdInvitations.Remove(invitation);
        await SaveAsync(context, Taken(name), ct);
        return true;
    }

    /// <summary>The person asked says no, or someone in the household takes it back.</summary>
    public async Task<bool> WithdrawAsync(Guid accountId, Guid invitationId, CancellationToken ct)
    {
        await using var context = await db.CreateDbContextAsync(ct);
        return await context.HouseholdInvitations
            .Where(i => i.Id == invitationId
                && (i.AccountId == accountId || context.HouseholdMembers.Any(m => m.AccountId == accountId && m.HouseholdId == i.HouseholdId)))
            .ExecuteDeleteAsync(ct) > 0;
    }

    /// <summary>Leaving, or being taken out by whoever's been in it longest. The last to leave ends it.</summary>
    public async Task<bool> RemoveAsync(Guid accountId, Guid memberId, CancellationToken ct)
    {
        await using var context = await db.CreateDbContextAsync(ct);
        var me = await MemberAsync(context, accountId, ct);
        var members = await MembersOf(context, me.HouseholdId).ToListAsync(ct);
        if (members.All(m => m.AccountId != memberId))
        {
            return false;
        }

        var home = await context.Households.Where(h => h.Id == me.HouseholdId).Select(h => h.HomeAccountId).FirstAsync(ct);
        var leader = await LeaderAsync(context, members, home, ct);
        if (memberId != accountId && leader.AccountId != accountId)
        {
            throw new HouseholdException($"Only {leader.Name}, who's been in it longest, can do that.");
        }

        // The last to leave ends it, and keeps the shopping list: there's nobody else for it to belong to.
        if (members.Count == 1)
        {
            await context.ShoppingItems.Where(i => i.HouseholdId == me.HouseholdId).ExecuteUpdateAsync(
                i => i.SetProperty(x => x.AccountId, (Guid?)accountId).SetProperty(x => x.HouseholdId, (Guid?)null).SetProperty(x => x.AddedBy, (string?)null), ct);
        }

        await context.HouseholdMembers.Where(m => m.AccountId == memberId && m.HouseholdId == me.HouseholdId).ExecuteDeleteAsync(ct);
        await context.Households.Where(h => h.Id == me.HouseholdId && h.HomeAccountId == memberId)
            .ExecuteUpdateAsync(h => h.SetProperty(x => x.HomeAccountId, (Guid?)null), ct);
        await context.Households
            .Where(h => h.Id == me.HouseholdId && !context.HouseholdMembers.Any(m => m.HouseholdId == h.Id))
            .ExecuteDeleteAsync(ct);
        return true;
    }

    /// <summary>Everyone's names in the account's household, their own first; none if they aren't in one.</summary>
    public async Task<IReadOnlyList<string>> NamesAsync(Guid accountId, CancellationToken ct)
    {
        await using var context = await db.CreateDbContextAsync(ct);
        return await context.HouseholdMembers
            .Where(m => context.HouseholdMembers.Any(me => me.AccountId == accountId && me.HouseholdId == m.HouseholdId))
            .OrderByDescending(m => m.AccountId == accountId).ThenBy(m => m.JoinedAt).ThenBy(m => m.AccountId)
            .Select(m => m.Name)
            .ToListAsync(ct);
    }

    /// <summary>The names of the others in the account's household who can be sent something, longest in it first.</summary>
    public async Task<IReadOnlyList<string>> OthersAsync(Guid accountId, CancellationToken ct)
    {
        await using var context = await db.CreateDbContextAsync(ct);
        return [.. (await RecipientsAsync(context, accountId, ct)).Select(m => m.Name)];
    }

    /// <summary>Sends <paramref name="text"/> to one of the others, by name, or to <see cref="Everyone"/>. Who it went to.</summary>
    public async Task<IReadOnlyList<string>> SendAsync(Guid accountId, string to, string text, CancellationToken ct)
    {
        await using var context = await db.CreateDbContextAsync(ct);
        var (me, recipients) = await ForAsync(context, accountId, to, ct);
        var now = clock.GetUtcNow();
        var hourAgo = now.AddHours(-1);
        if (await context.HouseholdMessages.CountAsync(m => m.FromAccountId == accountId && m.SentAt > hourAgo, ct) + recipients.Count > MaxPerHour)
        {
            throw new HouseholdException("That's too many messages in an hour. Try again later.");
        }

        context.HouseholdMessages.AddRange(recipients.Select(m => new HouseholdMessage
        {
            FromAccountId = accountId,
            FromName = me.Name,
            ToAccountId = m.AccountId,
            Text = text,
            SentAt = now,
        }));
        await context.SaveChangesAsync(ct);
        Poke();
        return [.. recipients.Select(m => m.Name)];
    }

    /// <summary>
    /// Who <paramref name="to"/> means among the others in the household - one of them by name, or
    /// <see cref="Everyone"/> - and who's asking.
    /// </summary>
    public async Task<(HouseholdMember Me, IReadOnlyList<HouseholdMember> Others)> ForAsync(Guid accountId, string to, CancellationToken ct)
    {
        await using var context = await db.CreateDbContextAsync(ct);
        return await ForAsync(context, accountId, to, ct);
    }

    private static async Task<(HouseholdMember Me, IReadOnlyList<HouseholdMember> Others)> ForAsync(
        FamiliarDbContext context, Guid accountId, string to, CancellationToken ct)
    {
        var me = await MemberAsync(context, accountId, ct);
        var others = await RecipientsAsync(context, accountId, ct);
        var wanted = to.Trim();
        IReadOnlyList<HouseholdMember> meant = IsEveryone(wanted)
            ? others
            : [.. others.Where(m => string.Equals(m.Name, wanted, StringComparison.OrdinalIgnoreCase))];
        return meant.Count > 0
            ? (me, meant)
            : throw new HouseholdException(others.Count == 0
                ? "There's nobody else in their household."
                : $"There's no {wanted} in their household, only {string.Join(", ", others.Select(m => m.Name))}.");
    }

    /// <summary>Who has a message waiting to be said.</summary>
    public async Task<IReadOnlyList<Guid>> WaitingForAsync(CancellationToken ct)
    {
        var since = clock.GetUtcNow() - Late;
        await using var context = await db.CreateDbContextAsync(ct);
        return await context.HouseholdMessages.Where(m => m.DeliveredAt == null && m.SentAt > since).Select(m => m.ToAccountId).Distinct().ToListAsync(ct);
    }

    /// <summary>The messages waiting to be said to someone, in the order they were sent.</summary>
    public async Task<IReadOnlyList<WaitingMessage>> WaitingAsync(Guid accountId, CancellationToken ct)
    {
        var since = clock.GetUtcNow() - Late;
        await using var context = await db.CreateDbContextAsync(ct);
        return await context.HouseholdMessages.AsNoTracking()
            .Where(m => m.ToAccountId == accountId && m.DeliveredAt == null && m.SentAt > since)
            .OrderBy(m => m.SentAt).ThenBy(m => m.Id)
            .Select(m => new WaitingMessage(m.Id, m.FromName, m.Text, m.SentAt))
            .ToListAsync(ct);
    }

    /// <summary>It's been given to their familiar to say. <paramref name="heard"/>: with somewhere open to hear it.</summary>
    public async Task DeliveredAsync(Guid messageId, bool heard, CancellationToken ct)
    {
        DateTimeOffset? now = clock.GetUtcNow();
        await using var context = await db.CreateDbContextAsync(ct);
        await context.HouseholdMessages.Where(m => m.Id == messageId)
            .ExecuteUpdateAsync(m => m.SetProperty(x => x.DeliveredAt, now).SetProperty(x => x.NotifiedAt, x => heard ? now : x.NotifiedAt), ct);
    }

    /// <summary>
    /// The messages to show as notifications: the last few minutes' (a client knows which it has
    /// shown), and any that nobody has heard or been told of yet - a phone that was off all afternoon.
    /// </summary>
    public async Task<IReadOnlyList<WaitingMessage>> ToNotifyAsync(Guid accountId, TimeSpan recent, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var (since, late) = (now - recent, now - Late);
        await using var context = await db.CreateDbContextAsync(ct);
        var messages = await context.HouseholdMessages
            .Where(m => m.ToAccountId == accountId && (m.SentAt >= since || (m.NotifiedAt == null && m.SentAt >= late)))
            .OrderBy(m => m.SentAt).ThenBy(m => m.Id)
            .ToListAsync(ct);
        foreach (var message in messages)
        {
            message.NotifiedAt ??= now;
        }

        await context.SaveChangesAsync(ct);
        return [.. messages.Select(m => new WaitingMessage(m.Id, m.FromName, m.Text, m.SentAt))];
    }

    public async Task ForgetOldAsync(CancellationToken ct)
    {
        var before = clock.GetUtcNow() - Kept;
        await using var context = await db.CreateDbContextAsync(ct);
        await context.HouseholdMessages.Where(m => m.SentAt < before).ExecuteDeleteAsync(ct);
    }

    /// <summary>Waits until something's sent, or for <paramref name="most"/>.</summary>
    internal Task WaitAsync(TimeSpan most, CancellationToken ct) => _sent.WaitAsync(most, ct);

    /// <summary>Something may be waiting to be said.</summary>
    internal void Poke()
    {
        try
        {
            _sent.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already poked, and one is enough: everything waiting is looked for.
        }
    }

    /// <summary>
    /// Who the model's <paramref name="to"/> is, going by what the user said. "Tell the family" went
    /// only to the home's account ("Home", "Household Computer"), its name being the nearest, and the
    /// others weren't told though they'd been said to be. So that's everyone, unless they also said
    /// the name it gave.
    /// </summary>
    internal static string Meant(string to, string? asked)
    {
        var name = Regex.Escape(to.Trim());

        // Its whole name first: "the household computer" isn't the household.
        var rest = name.Contains(@"\ ", StringComparison.Ordinal)
            ? Regex.Replace(asked ?? "", $@"(?<!\w){name}(?!\w)", "\u0001", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            : asked ?? "";
        if (rest.Contains('\u0001', StringComparison.Ordinal) || !TheFamily().IsMatch(rest))
        {
            return to;
        }

        return Regex.IsMatch(TheFamily().Replace(rest, " "), $@"(?<!\w){name}(?!\w)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ? to : Everyone;
    }

    internal static bool IsEveryone(string name) => EveryoneWords().IsMatch(name.Trim());

    private static IQueryable<HouseholdMember> MembersOf(FamiliarDbContext context, Guid householdId) =>
        context.HouseholdMembers.AsNoTracking().Where(m => m.HouseholdId == householdId).OrderBy(m => m.JoinedAt).ThenBy(m => m.AccountId);

    /// <summary>
    /// Who can take the others out: whoever's been in it longest, of those who can sign in and aren't
    /// the home's account.
    /// </summary>
    private static async Task<HouseholdMember> LeaderAsync(FamiliarDbContext context, IReadOnlyList<HouseholdMember> members, Guid? home, CancellationToken ct)
    {
        var ids = members.Select(m => m.AccountId).ToList();
        var disabled = await context.Accounts.Where(a => ids.Contains(a.Id) && a.IsDisabled).Select(a => a.Id).ToListAsync(ct);
        return members.OrderBy(m => disabled.Contains(m.AccountId)).ThenBy(m => m.AccountId == home).First();
    }

    private static async Task<IReadOnlyList<HouseholdMember>> RecipientsAsync(FamiliarDbContext context, Guid accountId, CancellationToken ct) =>
        await context.HouseholdMembers.AsNoTracking()
            .Where(m => m.AccountId != accountId
                && context.HouseholdMembers.Any(me => me.AccountId == accountId && me.HouseholdId == m.HouseholdId)
                && context.Accounts.Any(a => a.Id == m.AccountId && !a.IsDisabled))
            .OrderBy(m => m.JoinedAt).ThenBy(m => m.AccountId)
            .ToListAsync(ct);

    private static async Task<HouseholdMember> MemberAsync(FamiliarDbContext context, Guid accountId, CancellationToken ct) =>
        await context.HouseholdMembers.FirstOrDefaultAsync(m => m.AccountId == accountId, ct)
        ?? throw new HouseholdException("You're not in a household.");

    private static async Task NotInOneAsync(FamiliarDbContext context, Guid accountId, CancellationToken ct)
    {
        if (await context.HouseholdMembers.AnyAsync(m => m.AccountId == accountId, ct))
        {
            throw new HouseholdException("You're in a household already. Leave it first.");
        }
    }

    /// <summary>Saves, with the database's own rules (one household each, one of each name) as the last word.</summary>
    private static async Task SaveAsync(FamiliarDbContext context, string clash, CancellationToken ct)
    {
        try
        {
            await context.SaveChangesAsync(ct);
        }
        catch (DbUpdateException exception) when (exception.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
        {
            throw new HouseholdException(clash);
        }
    }

    private static string Taken(string name) => $"Someone in the household is called {name} already.";

    private static string HouseholdName(string? name)
    {
        var cleaned = name?.Trim() ?? "";
        return cleaned.Length is > 0 and <= Household.MaxName && Names().IsMatch(cleaned)
            ? cleaned
            : throw new HouseholdException($"Give the household a name: up to {Household.MaxName} letters, numbers and spaces.");
    }

    private static string MemberName(string? name)
    {
        var cleaned = name?.Trim() ?? "";
        return IsName(cleaned)
            ? cleaned
            : throw new HouseholdException($"Say what the household calls you: up to {HouseholdMember.MaxName} letters, numbers and spaces, and not \"{Everyone}\".");
    }

    /// <summary>
    /// Plain names only: they're in the others' prompts, as who their familiar can message, so one
    /// can't be long enough or odd enough to be an instruction.
    /// </summary>
    private static bool IsName(string name) => name.Length is > 0 and <= HouseholdMember.MaxName && Names().IsMatch(name) && !IsEveryone(name);

    [GeneratedRegex(@"^[\p{L}\p{N}][\p{L}\p{M}\p{N} .'’_-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex Names();

    [GeneratedRegex(@"^(everyone|everybody|all|all of them|the family|the household)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EveryoneWords();

    /// <summary>The lot of them, as who's being told: "tell the family", "a message to our household", not "the family calendar".</summary>
    [GeneratedRegex(@"\b(tell|let|ask|remind|warn|message|inform|notify|to|for)\s+(all\s+)?(the|my|our)\s+(whole\s+|entire\s+)?(family|household)\b(?!\s+(calendar|list|shopping))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TheFamily();
}
