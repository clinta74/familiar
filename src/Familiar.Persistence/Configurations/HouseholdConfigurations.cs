using Familiar.Domain.Accounts;
using Familiar.Domain.Calendars;
using Familiar.Domain.Households;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Familiar.Persistence.Configurations;

internal sealed class HouseholdConfiguration : IEntityTypeConfiguration<Household>
{
    public void Configure(EntityTypeBuilder<Household> builder)
    {
        builder.ToTable("Households");
        builder.Property(h => h.Id).HasDefaultValueSql("uuidv7()");
        builder.Property(h => h.Name).HasMaxLength(Household.MaxName).IsRequired();
        builder.HasOne<Account>().WithMany().HasForeignKey(h => h.HomeAccountId).OnDelete(DeleteBehavior.SetNull);
    }
}

internal sealed class HouseholdMemberConfiguration : IEntityTypeConfiguration<HouseholdMember>
{
    public void Configure(EntityTypeBuilder<HouseholdMember> builder)
    {
        builder.ToTable("HouseholdMembers");

        // One household at a time.
        builder.HasKey(m => m.AccountId);
        builder.Property(m => m.AccountId).ValueGeneratedNever();
        builder.Property(m => m.Name).HasColumnType("citext").HasMaxLength(HouseholdMember.MaxName).IsRequired();
        builder.HasOne<Account>().WithOne().HasForeignKey<HouseholdMember>(m => m.AccountId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Household>().WithMany().HasForeignKey(m => m.HouseholdId).OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(m => new { m.HouseholdId, m.Name }).IsUnique();
    }
}

internal sealed class HouseholdInvitationConfiguration : IEntityTypeConfiguration<HouseholdInvitation>
{
    public void Configure(EntityTypeBuilder<HouseholdInvitation> builder)
    {
        builder.ToTable("HouseholdInvitations");
        builder.Property(i => i.Id).HasDefaultValueSql("uuidv7()");
        builder.Property(i => i.InvitedBy).HasMaxLength(HouseholdMember.MaxName).IsRequired();
        builder.HasOne<Household>().WithMany().HasForeignKey(i => i.HouseholdId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Account>().WithMany().HasForeignKey(i => i.AccountId).OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(i => new { i.HouseholdId, i.AccountId }).IsUnique();
    }
}

internal sealed class HouseholdEventConfiguration : IEntityTypeConfiguration<HouseholdEvent>
{
    public void Configure(EntityTypeBuilder<HouseholdEvent> builder)
    {
        builder.ToTable("HouseholdEvents");
        builder.Property(e => e.Id).HasDefaultValueSql("uuidv7()");
        builder.Property(e => e.AddedBy).HasMaxLength(HouseholdMember.MaxName).IsRequired();
        builder.Property(e => e.Title).HasMaxLength(CalendarEvent.MaxTitleLength).IsRequired();
        builder.HasOne<Household>().WithMany().HasForeignKey(e => e.HouseholdId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Account>().WithMany().HasForeignKey(e => e.AddedByAccountId).OnDelete(DeleteBehavior.SetNull);
        builder.HasIndex(e => new { e.HouseholdId, e.StartsAt });
    }
}

internal sealed class HouseholdMessageConfiguration : IEntityTypeConfiguration<HouseholdMessage>
{
    public void Configure(EntityTypeBuilder<HouseholdMessage> builder)
    {
        builder.ToTable("HouseholdMessages");
        builder.Property(m => m.Id).HasDefaultValueSql("uuidv7()");
        builder.Property(m => m.FromName).HasMaxLength(HouseholdMember.MaxName).IsRequired();
        builder.Property(m => m.Text).HasMaxLength(HouseholdMessage.MaxText).IsRequired();
        builder.HasOne<Account>().WithMany().HasForeignKey(m => m.FromAccountId).OnDelete(DeleteBehavior.SetNull);
        builder.HasOne<Account>().WithMany().HasForeignKey(m => m.ToAccountId).OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(m => new { m.ToAccountId, m.SentAt });
        builder.HasIndex(m => new { m.FromAccountId, m.SentAt });
    }
}
