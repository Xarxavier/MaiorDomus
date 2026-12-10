using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Maiordomus.Infrastructure.EntityFramework.Postgres.Configurations;

public sealed class WorkspaceSelectionConfiguration : IEntityTypeConfiguration<WorkspaceSelection>
{
    public void Configure(EntityTypeBuilder<WorkspaceSelection> builder)
    {
        builder.ToTable("workspace_selections");
        builder.HasKey(s => s.UserId);
        builder.Property(s => s.UserId).HasColumnName("user_id").ValueGeneratedNever();
        // Lowercase text, matching the check constraint of the 0.0.6 script.
        builder.Property(s => s.Mode).HasColumnName("mode")
            .HasConversion(v => v.ToString().ToLowerInvariant(), v => Enum.Parse<WorkspaceMode>(v, true));
        builder.Property(s => s.Machine).HasColumnName("machine");
        builder.Property(s => s.TabId).HasColumnName("tab_id");
        builder.Property(s => s.UpdatedAt).HasColumnName("updated_at");
        builder.Property(s => s.WorkEnabled).HasColumnName("work_enabled");
        builder.Property(s => s.Asleep).HasColumnName("asleep");
        builder.Property(s => s.EchoPrompts).HasColumnName("echo_prompts");
        builder.HasOne<User>().WithOne().HasForeignKey<WorkspaceSelection>(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}
