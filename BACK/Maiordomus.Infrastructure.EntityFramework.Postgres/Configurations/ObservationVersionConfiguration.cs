using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Maiordomus.Infrastructure.EntityFramework.Postgres.Configurations;

public sealed class ObservationVersionConfiguration : IEntityTypeConfiguration<ObservationVersion>
{
    public void Configure(EntityTypeBuilder<ObservationVersion> builder)
    {
        builder.ToTable("observation_versions");
        builder.HasKey(v => new { v.ObservationId, v.Version });
        builder.Property(v => v.ObservationId).HasColumnName("observation_id");
        builder.Property(v => v.Version).HasColumnName("version").ValueGeneratedNever();
        builder.Property(v => v.Title).HasColumnName("title").IsRequired();
        builder.Property(v => v.Content).HasColumnName("content").IsRequired();
        builder.Property(v => v.CreatedAt).HasColumnName("created_at");
        builder.HasOne<Observation>().WithMany().HasForeignKey(v => v.ObservationId).OnDelete(DeleteBehavior.Cascade);
    }
}
