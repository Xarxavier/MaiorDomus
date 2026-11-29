using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Maiordomus.Application.Tests.Support;

/// <summary>
/// Holds each context's first <typeparamref name="TEntity"/> read until every parallel caller has read it.
/// The in-memory database runs requests almost one after another, so without this a race test would
/// pass by luck; the barrier forces the worst interleaving a real burst of requests can produce.
/// Later reads on the same context pass straight through; the timeout keeps a broken test from hanging.
/// </summary>
public sealed class FirstReadBarrier<TEntity>(Barrier barrier) : IMaterializationInterceptor
{
    private readonly ConditionalWeakTable<DbContext, object> _released = [];

    public object InitializedInstance(MaterializationInterceptionData materializationData, object entity)
    {
        if (entity is TEntity && _released.TryAdd(materializationData.Context, new object()))
        {
            barrier.SignalAndWait(TimeSpan.FromSeconds(5));
        }

        return entity;
    }
}
