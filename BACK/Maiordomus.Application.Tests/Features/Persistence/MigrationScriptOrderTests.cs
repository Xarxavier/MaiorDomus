using Maiordomus.Infrastructure.EntityFramework.Postgres.Migrations;

namespace Maiordomus.Application.Tests.Features.Persistence;

public class MigrationScriptOrderTests
{
    private const string Prefix = "Maiordomus.Infrastructure.EntityFramework.Postgres.Migrations.";

    [Fact]
    public void Scripts_run_in_version_order_not_name_order()
    {
        string[] names = [$"{Prefix}0.1.0.sql", $"{Prefix}0.0.10.sql", $"{Prefix}0.0.2.sql", $"{Prefix}0.0.1.sql", $"{Prefix}1.0.0.sql"];

        var sorted = names.Order(DataBaseInitializer.ScriptOrder).ToArray();

        Assert.Equal([$"{Prefix}0.0.1.sql", $"{Prefix}0.0.2.sql", $"{Prefix}0.0.10.sql", $"{Prefix}0.1.0.sql", $"{Prefix}1.0.0.sql"], sorted);
    }

    [Fact]
    public void Only_identical_names_compare_equal_so_journal_matching_stays_exact()
    {
        // DbUp also uses the comparer to match scripts against the journal: names that parse to the same
        // version but are spelled differently must stay distinct, and an identical name must match.
        Assert.Equal(0, DataBaseInitializer.ScriptOrder.Compare($"{Prefix}0.0.2.sql", $"{Prefix}0.0.2.sql"));
        Assert.NotEqual(0, DataBaseInitializer.ScriptOrder.Compare($"{Prefix}0.0.2.sql", $"{Prefix}0.0.02.sql"));
    }

    [Fact]
    public void Names_without_a_version_sort_after_versioned_ones_by_name()
    {
        string[] names = [$"{Prefix}zeta.sql", $"{Prefix}0.0.10.sql", $"{Prefix}alpha.sql", $"{Prefix}0.0.9.sql"];

        var sorted = names.Order(DataBaseInitializer.ScriptOrder).ToArray();

        Assert.Equal([$"{Prefix}0.0.9.sql", $"{Prefix}0.0.10.sql", $"{Prefix}alpha.sql", $"{Prefix}zeta.sql"], sorted);
    }
}
