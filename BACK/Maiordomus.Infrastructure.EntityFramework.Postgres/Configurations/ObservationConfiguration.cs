using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Maiordomus.Infrastructure.EntityFramework.Postgres.Configurations;

/// <summary>
/// Maps <c>observations</c>. The generated <c>search_vector</c> column is deliberately not mapped:
/// Postgres computes it, EF must never write it, and only the raw-SQL search reads it.
/// </summary>
public sealed class ObservationConfiguration : IEntityTypeConfiguration<Observation>
{
    public void Configure(EntityTypeBuilder<Observation> builder)
    {
        builder.ToTable("observations");
        builder.HasKey(o => o.Id);
        builder.Property(o => o.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(o => o.UserId).HasColumnName("user_id");
        builder.Property(o => o.Type).HasColumnName("type").IsRequired();
        builder.Property(o => o.Title).HasColumnName("title").IsRequired();
        builder.Property(o => o.Content).HasColumnName("content").IsRequired();
        builder.Property(o => o.TopicKey).HasColumnName("topic_key");
        builder.Property(o => o.NormalizedHash).HasColumnName("normalized_hash").IsRequired();
        builder.Property(o => o.RevisionCount).HasColumnName("revision_count");
        builder.Property(o => o.DuplicateCount).HasColumnName("duplicate_count");
        builder.Property(o => o.Pinned).HasColumnName("pinned");
        builder.Property(o => o.ReviewAfter).HasColumnName("review_after");
        builder.Property(o => o.LastSeenAt).HasColumnName("last_seen_at");
        builder.Property(o => o.CreatedAt).HasColumnName("created_at");
        builder.Property(o => o.UpdatedAt).HasColumnName("updated_at");
        builder.Property(o => o.DeletedAt).HasColumnName("deleted_at");
        builder.HasOne<User>().WithMany().HasForeignKey(o => o.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}
