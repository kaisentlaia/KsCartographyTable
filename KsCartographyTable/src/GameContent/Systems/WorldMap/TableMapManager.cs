using System.Diagnostics;
using Kaisentlaia.KsCartographyTableMod.API.Common;
using Vintagestory.API.Server;

namespace Kaisentlaia.KsCartographyTableMod.GameContent
{
	public class TableMapManager
	{
		public ICoreServerAPI CoreServerAPI;
		public TableMapManager(ICoreServerAPI api) {
			CoreServerAPI = api;
		}

		public void UpdateMap(IServerPlayer fromPlayer, MapSyncPacket packet, ServerMapDB mapDB)
		{
			KsCartographyTableModSystem.DebugLog(CoreServerAPI, $"UpdateMap with {packet.Pieces.Count} pieces, mapdb exists {mapDB != null}");
			if (mapDB != null)
			{
				var stopwatch = Settings.VerboseDebug ? Stopwatch.StartNew() : null;

				mapDB.SetMapPieces(packet.Pieces);
				stopwatch?.Stop();
				var setMapPiecesMs = stopwatch?.Elapsed.TotalMilliseconds ?? 0;

				// Incremental bookkeeping: register the ids right after the pieces were
				// successfully committed (SetMapPieces commits the whole batch in one
				// transaction, so a returning call means every piece is durable), and
				// before the player-mapping step, so a failure there cannot desync the
				// id cache from the database. There must be NO full database id scan
				// here - the table may hold hundreds of thousands of map pieces and
				// this method runs for every single upload packet.
				stopwatch?.Restart();
				mapDB.RegisterMapPieces(packet.Pieces.Keys);
				stopwatch?.Stop();
				var idCacheMs = stopwatch?.Elapsed.TotalMilliseconds ?? 0;

				stopwatch?.Restart();
				mapDB.SetMapPiecesForPlayer(packet.Pieces, fromPlayer);
				stopwatch?.Stop();
				var playerMappingMs = stopwatch?.Elapsed.TotalMilliseconds ?? 0;

				if (stopwatch != null)
				{
					KsCartographyTableModSystem.DebugLog(CoreServerAPI,
						$"[KCT Perf] Upload batch: pieces={packet.Pieces.Count} knownPiecesTotal={mapDB.KnownMapPieceCount} setMapPiecesMs={setMapPiecesMs:F1} idCacheMs={idCacheMs:F1} playerMappingMs={playerMappingMs:F1}");
				}
			}
		}
	}
}
