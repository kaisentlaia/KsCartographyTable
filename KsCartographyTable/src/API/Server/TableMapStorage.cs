using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Kaisentlaia.KsCartographyTableMod.API.Common;
using Kaisentlaia.KsCartographyTableMod.GameContent;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;

namespace Kaisentlaia.KsCartographyTableMod.API.Server
{
    /// <summary>
    /// Identifies a placed table to the worker. Remembers the map created for it, because
    /// more work may be queued before the main thread learns the id of the new map.
    /// </summary>
    internal sealed class TableMapKey
    {
        // Only used by the worker.
        internal string CreatedMapId;
        internal string ReplacedMapId;
    }

    /// <summary>
    /// What the worker needs to know about a table to find its map.
    /// </summary>
    internal sealed record TableMapRequest(TableMapKey Key, string MapId, string Position, bool IsEmpty, List<string> OldMapNames);

    internal sealed record TableMapContents(List<ulong> PieceIds, int WaypointCount, List<Vec3d> PalantirWaypoints)
    {
        internal static TableMapContents Read(ServerMapDB mapDB)
        {
            return new(mapDB.GetKnownMapPieceIds(), mapDB.GetSharedWaypointsCount(), mapDB.GetPalantirWaypointPositions());
        }
    }

    /// <summary>
    /// What a table must be told after its map was opened. Contents is null if the table
    /// already lists them.
    /// </summary>
    internal sealed record TableMapUpdate(string MapId, TableMapContents Contents);

    /// <summary>
    /// The map databases of the tables. Belongs to the worker thread: nothing here may be
    /// used by the main thread, and nothing here may touch the block entities.
    /// </summary>
    internal sealed class TableMapStorage(ICoreServerAPI api, string folder) : IDisposable
    {
        private readonly Dictionary<string, ServerMapDB> connections = [];

        /// <summary>
        /// Opens the map of a table. Every table has its own database, named after an id
        /// saved with the table, so it follows the table when it is moved, turned or its
        /// quill is taken. Tables without an id yet get one here.
        /// </summary>
        internal ServerMapDB Open(TableMapRequest table, out TableMapUpdate update)
        {
            update = null;
            string mapId = GetCurrentMapId(table);
            if (mapId == null)
            {
                // Up to version 2.0.4 the databases were named after the block id, so
                // equal tables shared one. Tables with saved data start with a copy.
                return Create(table, [.. table.OldMapNames.Select(GetPath).Where(File.Exists)], out update);
            }

            bool isMissing = !connections.ContainsKey(mapId) && !File.Exists(GetPath(mapId));
            ServerMapDB mapDB = Connect(mapId);
            if (mapDB.TablePosition == null)
            {
                mapDB.SetTablePosition(table.Position);
            }
            if (mapDB.TablePosition != table.Position)
            {
                // The map belongs to another table: this one was duplicated, e.g. by
                // copying the item in creative mode.
                return Create(table, [GetPath(mapId)], out update);
            }
            if (isMissing)
            {
                update = new(mapId, TableMapContents.Read(mapDB));
            }
            return mapDB;
        }

        /// <summary>
        /// Deletes the map of a destroyed table, unless it belongs to another one.
        /// </summary>
        internal void Delete(TableMapRequest table)
        {
            if (IsOwner(table, out _))
            {
                DeleteMap(GetCurrentMapId(table));
            }
        }

        /// <summary>
        /// Lets a table that was picked up keep its map wherever it is placed next.
        /// </summary>
        internal void Release(TableMapRequest table)
        {
            if (!IsOwner(table, out ServerMapDB mapDB))
            {
                return;
            }
            string mapId = GetCurrentMapId(table);
            if (mapId != table.MapId)
            {
                // Picked up before it knew about this map, so nothing can ever use it.
                DeleteMap(mapId);
                return;
            }
            mapDB.SetTablePosition(null);
        }

        private static string GetCurrentMapId(TableMapRequest table)
        {
            TableMapKey key = table.Key;
            return key.CreatedMapId != null && table.MapId == key.ReplacedMapId ? key.CreatedMapId : table.MapId;
        }

        /// <summary>
        /// False for tables that have no map of their own yet: the ones never used since
        /// they were placed, and duplicates still pointing to the map of the original.
        /// </summary>
        private bool IsOwner(TableMapRequest table, out ServerMapDB mapDB)
        {
            mapDB = null;
            string mapId = GetCurrentMapId(table);
            if (mapId == null || !File.Exists(GetPath(mapId)))
            {
                return false;
            }
            mapDB = Connect(mapId);
            return mapDB.TablePosition == table.Position;
        }

        private ServerMapDB Create(TableMapRequest table, List<string> mapsToCopy, out TableMapUpdate update)
        {
            string mapId = Guid.NewGuid().ToString("N");
            try
            {
                ServerMapDB mapDB = Connect(mapId);
                foreach (string path in mapsToCopy)
                {
                    api.Logger.Notification($"{CartographyTableConstants.MAP_EVENT} Copying map database {path} for the table at {table.Position}");
                    mapDB.CopyFrom(path);
                }
                mapDB.SetTablePosition(table.Position);

                // List what is really in the database. Players don't upload the pieces a
                // table lists, so listing a missing one would make it unrecoverable.
                update = new(mapId, table.IsEmpty ? null : TableMapContents.Read(mapDB));
                table.Key.ReplacedMapId = table.MapId;
                table.Key.CreatedMapId = mapId;
                return mapDB;
            }
            catch
            {
                // Leave no partial copy behind: the table keeps its data and tries again.
                DeleteMap(mapId);
                throw;
            }
        }

        private string GetPath(string name)
        {
            return Path.Combine(folder, name + ".db");
        }

        private ServerMapDB Connect(string mapId)
        {
            if (connections.TryGetValue(mapId, out ServerMapDB openMapDB))
            {
                return openMapDB;
            }

            string mapPath = GetPath(mapId);
            GamePaths.EnsurePathExists(folder);
            KsCartographyTableModSystem.DebugLog(api, $"Initializing map database at {mapPath}");
            ServerMapDB mapDB = new(api);
            string error = null;
            try
            {
                mapDB.OpenOrCreate(mapPath, ref error, true, true, false);
                if (error != null)
                {
                    throw new IOException(error);
                }
            }
            catch
            {
                mapDB.Dispose();
                throw;
            }
            connections.Add(mapId, mapDB);
            return mapDB;
        }

        private void DeleteMap(string mapId)
        {
            if (connections.Remove(mapId, out ServerMapDB mapDB))
            {
                mapDB.Dispose();
            }
            File.Delete(GetPath(mapId));
        }

        public void Dispose()
        {
            foreach (ServerMapDB connection in connections.Values)
            {
                try
                {
                    connection.Close();
                    connection.Dispose();
                }
                catch (Exception ex)
                {
                    api.Logger.Error("Error disposing map database: {0}", ex);
                }
            }
            connections.Clear();
        }
    }
}
