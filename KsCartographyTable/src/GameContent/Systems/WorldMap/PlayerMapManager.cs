using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Kaisentlaia.KsCartographyTableMod.API.Common;
using Vintagestory.API.Client;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace Kaisentlaia.KsCartographyTableMod.GameContent
{
	public class PlayerMapManager : IDisposable
	{
        WorldMapManager WorldMapManager;
		public ICoreClientAPI CoreClientAPI;
        ChunkMapLayer chunkMapLayer;
        public ChunkMapLayer ChunkMapLayer
        {
            get {
                if (chunkMapLayer == null)
                {
                    WorldMapManager = CoreClientAPI.ModLoader.GetModSystem<WorldMapManager>();
                    if (WorldMapManager != null)
                    {
                        chunkMapLayer = WorldMapManager.MapLayers.FirstOrDefault((MapLayer ml) => ml is ChunkMapLayer) as ChunkMapLayer;                    
                    }
                }

                return chunkMapLayer;
            }
        }
		MapDB playerMapDb;
		public MapDB PlayerMapDb
		{
			get
			{
				if (playerMapDb == null)
				{
                    var mapDbField = typeof(ChunkMapLayer).GetField("mapdb", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                    playerMapDb = mapDbField?.GetValue(ChunkMapLayer) as MapDB;
				}

				return playerMapDb;
			}
		}
		ServerMapDB playerMapDbReader;
		public ServerMapDB PlayerMapDbReader
		{
			get
			{
				if (playerMapDbReader == null)
				{
					string mapPath = Path.Combine(GamePaths.DataPath, "Maps", CoreClientAPI.World.SavegameIdentifier + ".db");
					playerMapDbReader = new ServerMapDB(CoreClientAPI);
					string error = null;
					playerMapDbReader.OpenOrCreate(mapPath, ref error, false, true, false);
				}

				return playerMapDbReader;
			}
		}
		public PlayerMapManager(ICoreClientAPI api) {
			CoreClientAPI = api;
            WorldMapManager = CoreClientAPI.ModLoader.GetModSystem<WorldMapManager>();
        }

        /// <summary>
        /// Stage 2: returns the sorted positions of the player's own map pieces that
        /// the table does not have yet, instead of loading all those pieces into
        /// memory. The pieces are fetched in pages while the upload session runs (see
        /// GetPageFromSortedPositions).
        /// </summary>
        public List<FastVec2i> GetMissingMapPiecePositions(BlockEntityCartographyTable blockEntity)
        {
            if (!blockEntity.IsAdvanced)
            {
                return [];
            }

            List<FastVec2i> playerMapPiecesIds = PlayerMapDbReader.GetAllMapPiecesIds();
            HashSet<ulong> tableMapPiecesIds = [.. blockEntity.Map.ExploredAreasIds];

            List<FastVec2i> missingPositions;
            if (tableMapPiecesIds.Count == 0)
            {
                missingPositions = [.. playerMapPiecesIds];
                KsCartographyTableModSystem.DebugLog(CoreClientAPI, $"no pieces ids on map, uploading all player's map pieces {missingPositions.Count}");
            }
            else
            {
                missingPositions = [.. playerMapPiecesIds.Where(id => !tableMapPiecesIds.Contains(id.ToChunkIndex()))];
                KsCartographyTableModSystem.DebugLog(CoreClientAPI, $"uploading filtered player's map pieces not present on map {missingPositions.Count}");
            }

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
            Dictionary<FastVec2i, MapPieceDB> pieces = PlayerMapDbReader.GetMapPiecesFromPositions(slice);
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

        internal void UpdateMap(MapSyncPacket packet)
        {
            PlayerMapDb.SetMapPieces(packet.Pieces);
        }

        public void Dispose()
        {
            KsCartographyTableModSystem.DebugLog(CoreClientAPI, $"disposing playerMapDbReader {playerMapDbReader}");
            playerMapDbReader?.Dispose();
            playerMapDbReader = null;
            playerMapDb?.Dispose();
            playerMapDb = null;
        }
    }
}
