using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Maiordomus.Infrastructure.EntityFramework.Postgres.Configurations;

public sealed class AgentVaultConfiguration : IEntityTypeConfiguration<AgentVault>
{
    public void Configure(EntityTypeBuilder<AgentVault> builder)
    {
        builder.ToTable("agent_vaults");
        builder.HasKey(v => v.UserId);
        builder.Property(v => v.UserId).HasColumnName("user_id").ValueGeneratedNever();
        builder.Property(v => v.Blob).HasColumnName("blob");
        // Updates carry "WHERE revision = <read value>": two machines writing at once cannot both win.
        builder.Property(v => v.Revision).HasColumnName("revision").IsConcurrencyToken();
        builder.Property(v => v.UpdatedAt).HasColumnName("updated_at");
        builder.HasOne<User>().WithOne().HasForeignKey<AgentVault>(v => v.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}
