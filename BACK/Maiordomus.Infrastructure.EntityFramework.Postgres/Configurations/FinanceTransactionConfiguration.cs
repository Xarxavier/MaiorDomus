using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Maiordomus.Infrastructure.EntityFramework.Postgres.Configurations;

public sealed class FinanceTransactionConfiguration : IEntityTypeConfiguration<FinanceTransaction>
{
    public void Configure(EntityTypeBuilder<FinanceTransaction> builder)
    {
        builder.ToTable("finance_transactions");
        builder.HasKey(t => t.Id);
        builder.Property(t => t.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(t => t.UserId).HasColumnName("user_id");
        builder.Property(t => t.AccountId).HasColumnName("account_id");
        builder.Property(t => t.AmountMinor).HasColumnName("amount_minor");
        builder.Property(t => t.Currency).HasColumnName("currency").IsRequired();
        builder.Property(t => t.Category).HasColumnName("category").IsRequired();
        builder.Property(t => t.Description).HasColumnName("description");
        builder.Property(t => t.OccurredOn).HasColumnName("occurred_on");
        builder.Property(t => t.CreatedAt).HasColumnName("created_at");
        builder.HasOne<User>().WithMany().HasForeignKey(t => t.UserId).OnDelete(DeleteBehavior.Cascade);
        // Composite key: a transaction can only point at an account of the same user (0.0.5.sql).
        builder.HasOne<FinanceAccount>().WithMany()
            .HasForeignKey(t => new { t.AccountId, t.UserId })
            .HasPrincipalKey(a => new { a.Id, a.UserId })
            .OnDelete(DeleteBehavior.Cascade);
    }
}
