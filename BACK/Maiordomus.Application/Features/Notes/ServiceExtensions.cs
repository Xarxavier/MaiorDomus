using Maiordomus.Application.Features.Notes.DeleteNote;
using Maiordomus.Application.Features.Notes.SaveNote;
using Maiordomus.Application.Features.Notes.SearchNotes;
using Microsoft.Extensions.DependencyInjection;

namespace Maiordomus.Application.Features.Notes;

public static class ServiceExtensions
{
    public static IServiceCollection AddNotesFeature(this IServiceCollection services)
    {
        services.AddScoped<ISaveNoteHandler, SaveNoteHandler>();
        services.AddScoped<ISearchNotesHandler, SearchNotesHandler>();
        services.AddScoped<IDeleteNoteHandler, DeleteNoteHandler>();
        return services;
    }
}
