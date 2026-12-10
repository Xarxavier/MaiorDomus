using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Maiordomus.Infrastructure.EntityFramework.Postgres.Configurations;

public sealed class ConversationMessageConfiguration : IEntityTypeConfiguration<ConversationMessage>
{
    public void Configure(EntityTypeBuilder<ConversationMessage> builder)
    {
        builder.ToTable("messages");
        builder.HasKey(m => m.Id);
        builder.Property(m => m.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(m => m.ConversationId).HasColumnName("conversation_id");
        builder.Property(m => m.UserId).HasColumnName("user_id");
        // Lowercase text, matching the check constraints of the 0.0.3 script.
        builder.Property(m => m.Direction).HasColumnName("direction")
            .HasConversion(v => v.ToString().ToLowerInvariant(), v => Enum.Parse<ConversationMessageDirection>(v, true));
        builder.Property(m => m.ChannelMessageId).HasColumnName("channel_message_id");
        builder.Property(m => m.Text).HasColumnName("text").IsRequired();
        builder.Property(m => m.Status).HasColumnName("status")
            .HasConversion(v => v.ToString().ToLowerInvariant(), v => Enum.Parse<ConversationMessageStatus>(v, true))
            // Every status change is conditional on the status it was read with (UPDATE ... WHERE status = old),
            // so a transition such as delivered -> answered happens once even under racing writers. No schema change.
            .IsConcurrencyToken();
        builder.Property(m => m.CreatedAt).HasColumnName("created_at");
        builder.Property(m => m.DeliveredAt).HasColumnName("delivered_at");
        builder.Property(m => m.AnsweredAt).HasColumnName("answered_at");
        builder.Property(m => m.Tainted).HasColumnName("tainted");
        // No foreign key: a plain reference to the prompt, used to tell pre-reset replies apart.
        builder.Property(m => m.ReplyToId).HasColumnName("reply_to_id");
        builder.HasIndex(m => new { m.ConversationId, m.ChannelMessageId }).IsUnique();
        builder.HasOne<User>().WithMany().HasForeignKey(m => m.UserId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Conversation>().WithMany().HasForeignKey(m => m.ConversationId).OnDelete(DeleteBehavior.Cascade);
    }
}
