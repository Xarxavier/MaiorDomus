using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Maiordomus.Infrastructure.EntityFramework.Postgres.Configurations;

public sealed class TerminalDeliveryConfiguration : IEntityTypeConfiguration<TerminalDelivery>
{
    public void Configure(EntityTypeBuilder<TerminalDelivery> builder)
    {
        builder.ToTable("terminal_deliveries");
        builder.HasKey(d => d.Id);
        builder.Property(d => d.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(d => d.UserId).HasColumnName("user_id");
        builder.Property(d => d.Machine).HasColumnName("machine").IsRequired();
        builder.Property(d => d.TabId).HasColumnName("tab_id").IsRequired();
        builder.Property(d => d.ProjectKey).HasColumnName("project_key");
        builder.Property(d => d.Text).HasColumnName("text").IsRequired();
        builder.Property(d => d.Status).HasColumnName("status").IsRequired().IsConcurrencyToken();
        builder.Property(d => d.Attempts).HasColumnName("attempts");
        builder.Property(d => d.Uncertain).HasColumnName("uncertain");
        builder.Property(d => d.LastError).HasColumnName("last_error");
        builder.Property(d => d.NextAttemptAt).HasColumnName("next_attempt_at");
        builder.Property(d => d.CreatedAt).HasColumnName("created_at");
        builder.Property(d => d.UpdatedAt).HasColumnName("updated_at");
        builder.Property(d => d.DeliveredAt).HasColumnName("delivered_at");
        builder.Property(d => d.NoticeRef).HasColumnName("notice_ref");
        builder.HasIndex(d => new { d.UserId, d.Machine, d.TabId, d.CreatedAt, d.Id });
        builder.HasOne<User>().WithMany().HasForeignKey(d => d.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}
