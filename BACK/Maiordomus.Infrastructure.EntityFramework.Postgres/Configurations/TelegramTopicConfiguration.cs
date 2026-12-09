using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Maiordomus.Infrastructure.EntityFramework.Postgres.Configurations;

public sealed class TelegramTopicConfiguration : IEntityTypeConfiguration<TelegramTopic>
{
    public void Configure(EntityTypeBuilder<TelegramTopic> builder)
    {
        builder.ToTable("telegram_topics");
        builder.HasKey(t => new { t.UserId, t.Key });
        builder.Property(t => t.UserId).HasColumnName("user_id").ValueGeneratedNever();
        builder.Property(t => t.Key).HasColumnName("key");
        builder.Property(t => t.ChatId).HasColumnName("chat_id");
        builder.Property(t => t.ThreadId).HasColumnName("thread_id");
        builder.HasIndex(t => new { t.ChatId, t.ThreadId }).IsUnique();
        builder.Property(t => t.Title).HasColumnName("title");
        builder.Property(t => t.Machine).HasColumnName("machine");
        builder.Property(t => t.TabId).HasColumnName("tab_id");
        builder.Property(t => t.CreatedAt).HasColumnName("created_at");
        builder.Property(t => t.UpdatedAt).HasColumnName("updated_at");
        builder.HasOne<TelegramLink>().WithMany().HasForeignKey(t => t.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}
