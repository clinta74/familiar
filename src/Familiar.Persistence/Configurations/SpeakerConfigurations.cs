using Familiar.Domain.Accounts;
using Familiar.Domain.Speakers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Familiar.Persistence.Configurations;

internal sealed class SpeakerConfiguration : IEntityTypeConfiguration<Speaker>
{
    public void Configure(EntityTypeBuilder<Speaker> builder)
    {
        builder.ToTable("Speakers");
        builder.Property(s => s.Id).HasDefaultValueSql("uuidv7()");
        builder.Property(s => s.Name).HasMaxLength(Speaker.MaxName).IsRequired();
        builder.Property(s => s.Room).HasMaxLength(Speaker.MaxRoom);
        builder.Property(s => s.Microphone).HasMaxLength(Speaker.MaxDevice).IsRequired();
        builder.Property(s => s.Loudspeaker).HasMaxLength(Speaker.MaxDevice).IsRequired();
        builder.Property(s => s.Version).HasMaxLength(40);
        builder.Property(s => s.DevicesJson).HasColumnType("jsonb").IsRequired();
        builder.Property(s => s.Problem).HasMaxLength(300);
        builder.HasOne<Account>().WithMany().HasForeignKey(s => s.AccountId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<AccessToken>().WithMany().HasForeignKey(s => s.DeviceId).OnDelete(DeleteBehavior.SetNull);
        builder.HasIndex(s => s.DeviceId).IsUnique();
        builder.HasIndex(s => s.AccountId);
    }
}

internal sealed class WakeWordConfiguration : IEntityTypeConfiguration<WakeWord>
{
    public void Configure(EntityTypeBuilder<WakeWord> builder)
    {
        builder.ToTable("WakeWords");
        builder.Property(w => w.Id).HasDefaultValueSql("uuidv7()");
        builder.Property(w => w.Phrase).HasMaxLength(WakeWord.MaxPhrase).IsRequired();
        builder.Property(w => w.Sha256).HasMaxLength(64).IsRequired();
        builder.Ignore(w => w.Key);
        builder.HasOne<Account>().WithMany().HasForeignKey(w => w.AccountId).OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(w => w.AccountId);
    }
}
