namespace Maiordomus.Application.Common.Entities;

/// <summary>
/// The user's agent vault: one opaque, client-side encrypted blob per user (mail account credentials and
/// similar secrets). The agent encrypts it with a key derived from a passphrase the server never sees, so
/// the server only stores and versions it. <see cref="Revision"/> grows by one on every write and guards
/// concurrent writers from several machines (optimistic concurrency).
/// </summary>
public class AgentVault
{
    public Guid UserId { get; set; }
    public string Blob { get; set; } = string.Empty;
    public int Revision { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
