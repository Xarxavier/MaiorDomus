using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Maiordomus.Infrastructure.EntityFramework.Postgres.Configurations;

public sealed class FinanceBudgetConfiguration : IEntityTypeConfiguration<FinanceBudget>
{
    public void Configure(EntityTypeBuilder<FinanceBudget> builder)
    {
        builder.ToTable("finance_budgets");
        builder.HasKey(b => b.Id);
        builder.Property(b => b.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(b => b.UserId).HasColumnName("user_id");
        builder.Property(b => b.Category).HasColumnName("category").IsRequired();
        builder.Property(b => b.Currency).HasColumnName("currency").IsRequired();
        builder.HasIndex(b => new { b.UserId, b.Category, b.Currency }).IsUnique();
        builder.Property(b => b.LimitMinor).HasColumnName("limit_minor");
        builder.Property(b => b.CreatedAt).HasColumnName("created_at");
        builder.Property(b => b.UpdatedAt).HasColumnName("updated_at");
        builder.HasOne<User>().WithMany().HasForeignKey(b => b.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}
