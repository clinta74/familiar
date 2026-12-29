using Familiar.Domain.Accounts;
using Familiar.Domain.Households;
using Familiar.Domain.Shopping;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Familiar.Persistence.Configurations;

internal sealed class ShoppingItemConfiguration : IEntityTypeConfiguration<ShoppingItem>
{
    public void Configure(EntityTypeBuilder<ShoppingItem> builder)
    {
        // On one list: an account's own, or a household's.
        builder.ToTable("ShoppingItems", t => t.HasCheckConstraint("ck_shopping_items_one_list", "(account_id IS NULL) <> (household_id IS NULL)"));
        builder.Property(i => i.Id).HasDefaultValueSql("uuidv7()");
        builder.Property(i => i.Text).HasMaxLength(ShoppingItem.MaxText).IsRequired();
        builder.HasOne<Account>().WithMany().HasForeignKey(i => i.AccountId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Household>().WithMany().HasForeignKey(i => i.HouseholdId).OnDelete(DeleteBehavior.Cascade);
        builder.Property(i => i.AddedBy).HasMaxLength(HouseholdMember.MaxName);
        builder.HasIndex(i => new { i.AccountId, i.AddedAt });
        builder.HasIndex(i => new { i.HouseholdId, i.AddedAt });
    }
}
