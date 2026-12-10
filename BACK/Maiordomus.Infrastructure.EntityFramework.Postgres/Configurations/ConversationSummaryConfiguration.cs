using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Maiordomus.Infrastructure.EntityFramework.Postgres.Configurations;

public sealed class ConversationSummaryConfiguration : IEntityTypeConfiguration<ConversationSummary>
{
    public void Configure(EntityTypeBuilder<ConversationSummary> builder)
    {
        builder.ToTable("conversation_summaries");
        builder.HasKey(s => s.ConversationId);
        builder.Property(s => s.ConversationId).HasColumnName("conversation_id").ValueGeneratedNever();
        builder.Property(s => s.UserId).HasColumnName("user_id");
        builder.Property(s => s.Text).HasColumnName("text").IsRequired();
        // No foreign key: it only records which prompt the summary was written during.
        builder.Property(s => s.CoversUntilMessageId).HasColumnName("covers_until_message_id");
        builder.Property(s => s.CoversUntilAt).HasColumnName("covers_until_at");
        builder.Property(s => s.UpdatedAt).HasColumnName("updated_at");
        builder.HasOne<Conversation>().WithOne().HasForeignKey<ConversationSummary>(s => s.ConversationId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<User>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}
