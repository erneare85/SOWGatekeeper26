using System;
using System.Collections.Generic;
using System.IO;

/// <summary>
/// Canonical logical roots captured in each server snapshot.
/// </summary>
public static class ServerSnapshotLogicalRoots
{
    public const string Database = "db";
    public const string Server = "server";
    public const string Lua = "Lua";
    public const string Saves = "Saves";

    public static readonly IReadOnlyList<string> RequiredRoots = new[]
    {
        Database,
        Server,
        Lua,
        Saves
    };

    /// <summary>
    /// Resolves a logical root name to its canonical persisted form when recognized.
    /// </summary>
    public static bool TryGetCanonicalRoot(string value, out string canonicalRoot)
    {
        canonicalRoot = null;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        foreach (string requiredRoot in RequiredRoots)
        {
            if (string.Equals(requiredRoot, value, StringComparison.Ordinal))
            {
                canonicalRoot = requiredRoot;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Resolves production logical roots to absolute source directories.
    /// </summary>
    public static IReadOnlyDictionary<string, string> CreateProductionSourceMap()
    {
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { Database, ServerPath.ServerDatabasePath() },
            { Server, ServerPath.ServerSettingsPath() },
            { Lua, ServerPath.ServerLuaPath() },
            { Saves, ServerPath.ServerBaseSavesPath() }
        };
    }
}
