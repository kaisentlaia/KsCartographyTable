using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Kaisentlaia.KsCartographyTableMod.API.Common;
using Microsoft.Data.Sqlite;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace Kaisentlaia.KsCartographyTableMod.GameContent
{
    /// <summary>
    /// The player's own map database. Belongs to the worker thread: nothing here may be used
    /// by the main thread. It has its own connection, because the game keeps another one open
    /// and uses it from a thread of its own.
    /// </summary>
	internal sealed class PlayerMapManager(ICoreClientAPI api, string mapPath) : IDisposable
	{
		private PlayerMapDB playerMapDb;
		private PlayerMapDB PlayerMapDb
		{
			get
			{
				if (playerMapDb == null)
				{
					PlayerMapDB mapDB = new(api);
					try
					{
						mapDB.Open(mapPath);
					}
					catch
					{
						mapDB.Dispose();
						throw;
					}
					playerMapDb = mapDB;
				}

				return playerMapDb;
			}
		}

        /// <summary>
        /// Stage 2: returns the sorted positions of the player's own map pieces that
        /// the table does not have yet, instead of loading all those pieces into
        /// memory. The pieces are fetched in pages while the upload session runs (see
        /// GetPageFromSortedPositions).
        /// </summary>
        public List<FastVec2i> GetMissingMapPiecePositions(List<ulong> tableMapPieceIds)
        {
            HashSet<ulong> knownPieceIds = [.. tableMapPieceIds];
            List<FastVec2i> missingPositions = [.. PlayerMapDb.GetAllMapPiecesIds().Where(id => !knownPieceIds.Contains(id.ToChunkIndex()))];
            KsCartographyTableModSystem.DebugLog(api, $"uploading {missingPositions.Count} player's map pieces not present on a map with {knownPieceIds.Count}");

            // Sort by chunk index so the page fetcher can keyset-page through the list.
            missingPositions.Sort(ComparePositions);
            return missingPositions;
        }

        /// <summary>
        /// Stage 2: fetches one page of pieces for the player's positions after the
        /// given keyset cursor, from the local map database. Called while the upload
        /// session runs, so the client never holds more than one page of pieces in
        /// memory even when uploading a fully explored map.
        /// </summary>
        public MapPiecePage GetPageFromSortedPositions(List<FastVec2i> sortedPositions, ulong lastPosition, int limit)
        {
            int start = FirstIndexAfterPosition(sortedPositions, lastPosition);
            int count = Math.Min(limit, sortedPositions.Count - start);
            if (count <= 0)
            {
                return new MapPiecePage([], lastPosition, hasMore: false);
            }

            List<FastVec2i> slice = sortedPositions.GetRange(start, count);
            Dictionary<FastVec2i, MapPieceDB> pieces = PlayerMapDb.GetMapPiecesFromPositions(slice);
            return new MapPiecePage(pieces, slice[^1].ToChunkIndex(), start + count < sortedPositions.Count);
        }

        private static int ComparePositions(FastVec2i a, FastVec2i b)
        {
            return a.ToChunkIndex().CompareTo(b.ToChunkIndex());
        }

        private static int FirstIndexAfterPosition(List<FastVec2i> sortedPositions, ulong position)
        {
            int low = 0;
            int high = sortedPositions.Count;
            while (low < high)
            {
                int middle = low + (high - low) / 2;
                if (sortedPositions[middle].ToChunkIndex() <= position)
                {
                    low = middle + 1;
                }
                else
                {
                    high = middle;
                }
            }
            return low;
        }

        /// <summary>
        /// Saves the downloaded pieces. FastMap patches this method to save them itself, and
        /// finds it by name: don't rename this class, the method, its parameter or
        /// MapSyncPacket.Pieces, and keep a single parameter.
        /// </summary>
        internal void UpdateMap(MapSyncPacket packet)
        {
            if (packet.Pieces.Count > 0)
            {
                PlayerMapDb.SetMapPieces(packet.Pieces);
            }
        }

        public void Dispose()
        {
            KsCartographyTableModSystem.DebugLog(api, $"disposing playerMapDb {playerMapDb}");
            playerMapDb?.Dispose();
            playerMapDb = null;
        }

        private sealed class PlayerMapDB(ICoreClientAPI api) : ServerMapDB(api)
        {
            /// <summary>
            /// OpenOrCreate can't open a map for writing while the game has it open too,
            /// although SQLite itself lets several connections share it.
            /// </summary>
            internal void Open(string path)
            {
                databaseFileName = path;
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                sqliteConn = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = path,
                    Mode = SqliteOpenMode.ReadWriteCreate,
                    Pooling = false
                }.ToString());
                sqliteConn.Open();
                using SqliteCommand command = sqliteConn.CreateCommand();
                command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=Normal;";
                command.ExecuteNonQuery();
                CreateTablesIfNotExists(sqliteConn);
                OnOpened();
            }
        }
    }
}
