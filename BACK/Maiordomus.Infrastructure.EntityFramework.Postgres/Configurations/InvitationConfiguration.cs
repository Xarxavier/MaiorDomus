using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Maiordomus.Infrastructure.EntityFramework.Postgres.Configurations;

public sealed class InvitationConfiguration : IEntityTypeConfiguration<Invitation>
{
    public void Configure(EntityTypeBuilder<Invitation> builder)
    {
        builder.ToTable("invitations");
        builder.HasKey(i => i.Id);
        builder.Property(i => i.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(i => i.Code).HasColumnName("code").IsRequired();
        builder.HasIndex(i => i.Code).IsUnique();
        builder.Property(i => i.Email).HasColumnName("email");
        builder.Property(i => i.Note).HasColumnName("note");
        builder.Property(i => i.CreatedByUserId).HasColumnName("created_by_user_id");
        builder.Property(i => i.CreatedAt).HasColumnName("created_at");
        builder.Property(i => i.ExpiresAt).HasColumnName("expires_at");
        builder.Property(i => i.UsedAt).HasColumnName("used_at");
        builder.Property(i => i.UsedByUserId).HasColumnName("used_by_user_id");
        builder.Property(i => i.Version).HasColumnName("xmin").HasColumnType("xid").IsRowVersion();

        // Declared so EF orders the writes like the 0.0.2 foreign keys require: a user created in the same
        // save as the invitation it uses (or creates) must be inserted first.
        builder.HasOne<User>().WithMany().HasForeignKey(i => i.CreatedByUserId).OnDelete(DeleteBehavior.SetNull);
        builder.HasOne<User>().WithMany().HasForeignKey(i => i.UsedByUserId).OnDelete(DeleteBehavior.SetNull);
    }
}
