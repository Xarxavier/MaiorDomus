namespace Maiordomus.Application.Features.Workspace.SetWorkEnabled;

/// <param name="Changed">False when Work was already in the requested state, or nothing was stored.</param>
/// <param name="Asleep">True when the assistant is asleep: then nothing was stored (<c>/wake</c> first).</param>
public sealed record SetWorkEnabledResponse(bool Changed, bool Asleep = false);
