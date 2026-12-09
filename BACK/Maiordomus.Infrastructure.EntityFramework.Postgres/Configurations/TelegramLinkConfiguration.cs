using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Maiordomus.Infrastructure.EntityFramework.Postgres.Configurations;

public sealed class TelegramLinkConfiguration : IEntityTypeConfiguration<TelegramLink>
{
    public void Configure(EntityTypeBuilder<TelegramLink> builder)
    {
        builder.ToTable("telegram_links");
        builder.HasKey(l => l.UserId);
        builder.Property(l => l.UserId).HasColumnName("user_id").ValueGeneratedNever();
        builder.Property(l => l.ChatId).HasColumnName("chat_id");
        builder.HasIndex(l => l.ChatId).IsUnique();
        builder.Property(l => l.LinkedAt).HasColumnName("linked_at");
        builder.Property(l => l.DashboardMessageId).HasColumnName("dashboard_message_id");
        builder.HasOne<User>().WithOne().HasForeignKey<TelegramLink>(l => l.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}
