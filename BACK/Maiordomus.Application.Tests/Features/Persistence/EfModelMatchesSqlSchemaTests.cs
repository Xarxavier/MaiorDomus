using System.Text;
using System.Text.RegularExpressions;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Infrastructure.EntityFramework.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Maiordomus.Application.Tests.Features.Persistence;

/// <summary>
/// DbUp owns the schema, but EF orders the writes of one save from the relationships it knows about. A
/// foreign key that exists in SQL but not in the EF model lets EF insert a referencing row before its
/// principal and the save fails. These tests build the Npgsql model without opening a connection and
/// check it against the REFERENCES clauses of the embedded <c>Migrations/*.sql</c>, so they run in plain CI.
/// </summary>
public class EfModelMatchesSqlSchemaTests
{
    private const string MigrationPrefix = "Maiordomus.Infrastructure.EntityFramework.Postgres.Migrations.";

    private static readonly Lazy<IModel> DesignModel = new(() =>
    {
        // Never opened: building the model needs the provider, not a server.
        var options = new DbContextOptionsBuilder<MaiordomusDbContext>()
            .UseNpgsql("Host=model-only.invalid;Database=model_only")
            .Options;
        using var context = new MaiordomusDbContext(options);
        return context.GetService<IDesignTimeModel>().Model;
    });

    private static readonly Lazy<IReadOnlyList<SqlForeignKey>> SqlForeignKeys = new(ParseMigrationForeignKeys);

    [Fact]
    public void Sql_parser_finds_the_known_foreign_keys()
    {
        // Guards the table-driven test below against passing vacuously if the parser breaks.
        var keys = SqlForeignKeys.Value;

        Assert.True(keys.Count >= 20, $"Only {keys.Count} foreign keys parsed from the migrations.");
        Assert.Contains(new SqlForeignKey("invitations", ["created_by_user_id"], "users", ["id"], "SET NULL"), keys);
        Assert.Contains(new SqlForeignKey("invitations", ["used_by_user_id"], "users", ["id"], "SET NULL"), keys);
        Assert.Contains(new SqlForeignKey("login_codes", ["invitation_id"], "invitations", ["id"], "CASCADE"), keys);
        Assert.Contains(new SqlForeignKey("finance_transactions", ["account_id", "user_id"], "finance_accounts", ["id", "user_id"], "CASCADE"), keys);
        // Retention: sessions and summaries go with their conversation and their user.
        Assert.Contains(new SqlForeignKey("conversation_sessions", ["conversation_id"], "conversations", ["id"], "CASCADE"), keys);
        Assert.Contains(new SqlForeignKey("conversation_sessions", ["user_id"], "users", ["id"], "CASCADE"), keys);
        Assert.Contains(new SqlForeignKey("conversation_summaries", ["conversation_id"], "conversations", ["id"], "CASCADE"), keys);
        Assert.Contains(new SqlForeignKey("conversation_summaries", ["user_id"], "users", ["id"], "CASCADE"), keys);
    }

    [Fact]
    public void Every_sql_foreign_key_is_declared_in_the_ef_model_with_the_same_delete_rule()
    {
        var missing = new List<string>();
        foreach (var sql in SqlForeignKeys.Value)
        {
            var match = EfForeignKeys().FirstOrDefault(ef => ef.SameColumnsAs(sql));
            if (match is null)
            {
                missing.Add($"{sql} has no EF relationship");
            }
            else if (!DeleteRuleMatches(sql.OnDelete, match.DeleteBehavior))
            {
                missing.Add($"{sql} is mapped with DeleteBehavior.{match.DeleteBehavior}");
            }
        }

        Assert.True(missing.Count == 0, string.Join(Environment.NewLine, missing));
    }

    [Fact]
    public void Every_ef_foreign_key_exists_in_sql()
    {
        // The reverse direction: EF must not assume a constraint the database does not have.
        var extra = EfForeignKeys()
            .Where(ef => !SqlForeignKeys.Value.Any(ef.SameColumnsAs))
            .Select(ef => ef.ToString())
            .ToList();

        Assert.True(extra.Count == 0, string.Join(Environment.NewLine, extra));
    }

    [Fact]
    public void Invitation_references_its_creator_and_user_with_set_null()
    {
        var invitation = DesignModel.Value.FindEntityType(typeof(Invitation))!;

        foreach (var property in new[] { nameof(Invitation.CreatedByUserId), nameof(Invitation.UsedByUserId) })
        {
            var fk = Assert.Single(invitation.GetForeignKeys(), k => k.Properties.Select(p => p.Name).SequenceEqual([property]));
            Assert.Equal(typeof(User), fk.PrincipalEntityType.ClrType);
            Assert.Equal(DeleteBehavior.SetNull, fk.DeleteBehavior);
        }
    }

    [Fact]
    public void Login_code_references_its_invitation_with_cascade()
    {
        var loginCode = DesignModel.Value.FindEntityType(typeof(LoginCode))!;

        var fk = Assert.Single(loginCode.GetForeignKeys(), k => k.Properties.Select(p => p.Name).SequenceEqual([nameof(LoginCode.InvitationId)]));
        Assert.Equal(typeof(Invitation), fk.PrincipalEntityType.ClrType);
        Assert.Equal(DeleteBehavior.Cascade, fk.DeleteBehavior);
    }

    [Fact]
    public void Finance_transaction_references_an_account_of_the_same_user()
    {
        var transaction = DesignModel.Value.FindEntityType(typeof(FinanceTransaction))!;

        var fk = Assert.Single(transaction.GetForeignKeys(), k => k.PrincipalEntityType.ClrType == typeof(FinanceAccount));
        Assert.Equal([nameof(FinanceTransaction.AccountId), nameof(FinanceTransaction.UserId)], fk.Properties.Select(p => p.Name));
        Assert.Equal([nameof(FinanceAccount.Id), nameof(FinanceAccount.UserId)], fk.PrincipalKey.Properties.Select(p => p.Name));
        Assert.Equal(DeleteBehavior.Cascade, fk.DeleteBehavior);
    }

    [Fact]
    public void No_entity_has_shadow_properties()
    {
        // A relationship declared on the wrong property makes EF invent a shadow foreign key column the
        // table does not have, which only fails at the first query against Postgres.
        var shadows = DesignModel.Value.GetEntityTypes()
            .SelectMany(e => e.GetProperties().Where(p => p.IsShadowProperty()).Select(p => $"{e.DisplayName()}.{p.Name}"))
            .ToList();

        Assert.True(shadows.Count == 0, string.Join(Environment.NewLine, shadows));
    }

    private static bool DeleteRuleMatches(string? sqlOnDelete, DeleteBehavior behavior) => sqlOnDelete switch
    {
        "CASCADE" => behavior == DeleteBehavior.Cascade,
        "SET NULL" => behavior == DeleteBehavior.SetNull,
        "RESTRICT" => behavior == DeleteBehavior.Restrict,
        null or "NO ACTION" => behavior is DeleteBehavior.NoAction or DeleteBehavior.ClientNoAction or DeleteBehavior.ClientSetNull,
        _ => false,
    };

    private static IEnumerable<EfForeignKey> EfForeignKeys() =>
        DesignModel.Value.GetEntityTypes().SelectMany(entity => entity.GetForeignKeys().Select(fk =>
        {
            var table = StoreObjectIdentifier.Table(entity.GetTableName()!, entity.GetSchema());
            var principal = StoreObjectIdentifier.Table(fk.PrincipalEntityType.GetTableName()!, fk.PrincipalEntityType.GetSchema());
            return new EfForeignKey(
                entity.GetTableName()!,
                fk.Properties.Select(p => p.GetColumnName(table)!).ToArray(),
                fk.PrincipalEntityType.GetTableName()!,
                fk.PrincipalKey.Properties.Select(p => p.GetColumnName(principal)!).ToArray(),
                fk.DeleteBehavior);
        }));

    // ---- SQL parsing -------------------------------------------------------------------------------

    private static readonly Regex TableStatement = new(
        @"^\s*(?:CREATE\s+TABLE(?:\s+IF\s+NOT\s+EXISTS)?|ALTER\s+TABLE(?:\s+IF\s+EXISTS)?(?:\s+ONLY)?)\s+(?:maiordomus\.)?(?<table>\w+)",
        RegexOptions.IgnoreCase);

    private static readonly Regex References = new(
        @"REFERENCES\s+(?:maiordomus\.)?(?<table>\w+)\s*\((?<columns>[^)]*)\)(?:\s+ON\s+DELETE\s+(?<onDelete>CASCADE|SET\s+NULL|SET\s+DEFAULT|RESTRICT|NO\s+ACTION))?",
        RegexOptions.IgnoreCase);

    private static readonly Regex TableLevelForeignKey = new(
        @"FOREIGN\s+KEY\s*\((?<columns>[^)]*)\)\s*$", RegexOptions.IgnoreCase);

    private static readonly Regex LeadingClauseNoise = new(
        @"^\s*(?:ADD\s+(?:COLUMN\s+)?(?:IF\s+NOT\s+EXISTS\s+)?)?", RegexOptions.IgnoreCase);

    private static IReadOnlyList<SqlForeignKey> ParseMigrationForeignKeys()
    {
        var assembly = typeof(MaiordomusDbContext).Assembly;
        var scripts = assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith(MigrationPrefix, StringComparison.Ordinal) && n.EndsWith(".sql", StringComparison.Ordinal))
            .ToList();
        Assert.NotEmpty(scripts);

        var keys = new List<SqlForeignKey>();
        foreach (var name in scripts)
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
            foreach (var statement in SplitStatements(StripComments(reader.ReadToEnd())))
            {
                var table = TableStatement.Match(statement);
                if (!table.Success)
                {
                    continue;
                }

                foreach (var element in SplitTopLevel(statement, table.Length))
                {
                    var reference = References.Match(element);
                    if (!reference.Success)
                    {
                        continue;
                    }

                    var before = element[..reference.Index];
                    var tableLevel = TableLevelForeignKey.Match(before);
                    var columns = tableLevel.Success
                        ? Columns(tableLevel.Groups["columns"].Value)
                        : [LeadingClauseNoise.Replace(before, "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[0].ToLowerInvariant()];

                    var onDelete = reference.Groups["onDelete"].Success
                        ? Regex.Replace(reference.Groups["onDelete"].Value.ToUpperInvariant(), @"\s+", " ")
                        : null;

                    keys.Add(new SqlForeignKey(
                        table.Groups["table"].Value.ToLowerInvariant(),
                        columns,
                        reference.Groups["table"].Value.ToLowerInvariant(),
                        Columns(reference.Groups["columns"].Value),
                        onDelete));
                }
            }
        }

        return keys;
    }

    private static string[] Columns(string list) =>
        list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(c => c.ToLowerInvariant())
            .ToArray();

    private static string StripComments(string sql)
    {
        var builder = new StringBuilder(sql.Length);
        var inString = false;
        for (var i = 0; i < sql.Length; i++)
        {
            if (sql[i] == '\'')
            {
                inString = !inString;
            }
            else if (!inString && sql[i] == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                while (i < sql.Length && sql[i] != '\n')
                {
                    i++;
                }
            }

            if (i < sql.Length)
            {
                builder.Append(sql[i]);
            }
        }

        return builder.ToString();
    }

    private static IEnumerable<string> SplitStatements(string sql) => Split(sql, ';', splitDepth: 0);

    /// <summary>
    /// The comma-separated elements of a statement: column and constraint definitions of a CREATE TABLE
    /// body, or the actions of an ALTER TABLE after its header.
    /// </summary>
    private static IEnumerable<string> SplitTopLevel(string statement, int headerLength)
    {
        var isCreate = statement.TrimStart().StartsWith("CREATE", StringComparison.OrdinalIgnoreCase);
        if (!isCreate)
        {
            return Split(statement[headerLength..], ',', splitDepth: 0);
        }

        var open = statement.IndexOf('(');
        var close = statement.LastIndexOf(')');
        return open < 0 || close <= open ? [] : Split(statement[(open + 1)..close], ',', splitDepth: 0);
    }

    private static IEnumerable<string> Split(string text, char separator, int splitDepth)
    {
        var depth = 0;
        var inString = false;
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\'')
            {
                inString = !inString;
            }
            else if (!inString && c == '(')
            {
                depth++;
            }
            else if (!inString && c == ')')
            {
                depth--;
            }
            else if (!inString && c == separator && depth == splitDepth)
            {
                yield return text[start..i];
                start = i + 1;
            }
        }

        if (start < text.Length && !string.IsNullOrWhiteSpace(text[start..]))
        {
            yield return text[start..];
        }
    }

    private sealed record SqlForeignKey(string Table, string[] Columns, string PrincipalTable, string[] PrincipalColumns, string? OnDelete)
    {
        public bool Equals(SqlForeignKey? other) =>
            other is not null
            && Table == other.Table
            && Columns.SequenceEqual(other.Columns)
            && PrincipalTable == other.PrincipalTable
            && PrincipalColumns.SequenceEqual(other.PrincipalColumns)
            && OnDelete == other.OnDelete;

        public override int GetHashCode() => HashCode.Combine(Table, PrincipalTable, OnDelete);

        public override string ToString() =>
            $"{Table}({string.Join(", ", Columns)}) -> {PrincipalTable}({string.Join(", ", PrincipalColumns)}) ON DELETE {OnDelete ?? "NO ACTION"}";
    }

    private sealed record EfForeignKey(string Table, string[] Columns, string PrincipalTable, string[] PrincipalColumns, DeleteBehavior DeleteBehavior)
    {
        /// <summary>Same table, principal and column pairs; the column order of a composite key may differ.</summary>
        public bool SameColumnsAs(SqlForeignKey sql) =>
            Table == sql.Table
            && PrincipalTable == sql.PrincipalTable
            && Pairs(Columns, PrincipalColumns).SetEquals(Pairs(sql.Columns, sql.PrincipalColumns));

        private static HashSet<(string, string)> Pairs(string[] columns, string[] principal) =>
            columns.Length == principal.Length ? columns.Zip(principal).ToHashSet() : [];

        public override string ToString() =>
            $"{Table}({string.Join(", ", Columns)}) -> {PrincipalTable}({string.Join(", ", PrincipalColumns)}) [{DeleteBehavior}]";
    }
}
