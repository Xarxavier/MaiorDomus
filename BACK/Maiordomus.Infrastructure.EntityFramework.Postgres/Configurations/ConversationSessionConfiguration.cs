using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Maiordomus.Infrastructure.EntityFramework.Postgres.Configurations;

public sealed class ConversationSessionConfiguration : IEntityTypeConfiguration<ConversationSession>
{
    public void Configure(EntityTypeBuilder<ConversationSession> builder)
    {
        builder.ToTable("conversation_sessions");
        builder.HasKey(s => new { s.ConversationId, s.Machine });
        builder.Property(s => s.ConversationId).HasColumnName("conversation_id");
        builder.Property(s => s.Machine).HasColumnName("machine").IsRequired();
        builder.Property(s => s.UserId).HasColumnName("user_id");
        builder.Property(s => s.ClaudeSessionId).HasColumnName("claude_session_id").IsRequired();
        builder.Property(s => s.Tainted).HasColumnName("tainted");
        builder.Property(s => s.LastTurnAt).HasColumnName("last_turn_at");
        builder.Property(s => s.CreatedAt).HasColumnName("created_at");
        builder.Property(s => s.UpdatedAt).HasColumnName("updated_at");
        builder.HasIndex(s => s.UserId);
        // Declared so EF orders inserts after their conversation and user (0.0.14 has both foreign keys).
        builder.HasOne<Conversation>().WithMany().HasForeignKey(s => s.ConversationId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<User>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}
