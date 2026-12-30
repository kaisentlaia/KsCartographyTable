
using Vintagestory.GameContent;
using Vintagestory.API.Common;
using Microsoft.Data.Sqlite;
using System.Collections.Generic;
using ProtoBuf;
using Vintagestory.API.MathTools;
using Vintagestory.API.Util;
using System;
using Kaisentlaia.KsCartographyTableMod.API.Common;

namespace Kaisentlaia.KsCartographyTableMod.GameContent
{
	[ProtoContract]
	public class MapSyncPacket
	{
		[ProtoMember(1)]
		public Dictionary<FastVec2i, MapPieceDB> Pieces { get; set; } = new Dictionary<FastVec2i, MapPieceDB>();

		[ProtoMember(2)]
		public bool IsFinalBatch { get; set; } = false;

		[ProtoMember(4)]
		public BlockPos BlockPos { get; set; } = null;

		[ProtoMember(5)]
		public WaypointSyncResult WaypointSyncResult { get; set; } = null;

		[ProtoMember(6)]
		public bool IncludeWaypoints { get; set; }

		/// <summary>
		/// Stage 2: set by the sending side of a transfer session (2.0.6+) to request an
		/// ack of this batch from the receiver. Never set on final batches (they end
		/// the session, nothing follows to pace).
		/// </summary>
		[ProtoMember(7)]
		public bool RequestAck { get; set; }
		public MapSyncPacket() { }

		public MapSyncPacket(Dictionary<FastVec2i, MapPieceDB> pieces, BlockPos blockPos) 
		{
			Pieces = pieces;
			BlockPos = blockPos;
			IsFinalBatch = false;
            WaypointSyncResult = null;
			IncludeWaypoints = false;
		}

		public MapSyncPacket(Dictionary<FastVec2i, MapPieceDB> pieces, BlockPos blockPos, bool isFinalBatch, WaypointSyncResult waypointSyncResult, bool includeWaypoints) 
		{
			Pieces = pieces;
			BlockPos = blockPos;
			IsFinalBatch = isFinalBatch;
            WaypointSyncResult = waypointSyncResult;
			IncludeWaypoints = includeWaypoints;
		}
	}

	public class ServerMapDB : MapDB
	{
		SqliteCommand getAllMapPiecesCmd;
		SqliteCommand getAllMapPieceIdsCmd;
		SqliteCommand setPlayerExploredMapPieceCmd;
		SqliteCommand getNewMapPiecesForPlayerCmd;
		SqliteCommand getNewMapPiecesForPlayerPageCmd;
		SqliteCommand getMapPieceWithPosCmd;
		SqliteCommand createWaypointsCmd;
		SqliteCommand updateWaypointsCmd;
		SqliteCommand getPlayerWaypointsCmd;
		SqliteCommand getMatchingWaypointCmd;
		SqliteCommand setDeletedWaypointsCmd;
		SqliteCommand getNewWaypointsForPlayerCmd;
		SqliteCommand getUpdatedWaypointsForPlayerCmd;
		SqliteCommand getDeletedWaypointsForPlayerCmd;
		SqliteCommand getWaypointsToDeleteCmd;
		ICoreAPI coreApi;

		/// <summary>
		/// Server-side in-memory cache of every map piece id (chunk index) currently stored
		/// in the mappiece table. Loaded once when the database is opened and then maintained
		/// incrementally, so that upload handling does not need to re-scan the whole table
		/// after every packet.
		/// </summary>
		readonly HashSet<ulong> knownMapPieceIds = [];

		public int KnownMapPieceCount => knownMapPieceIds.Count;

		/// <summary>
		/// Position of the table that owns this map. Null while the table is an item.
		/// </summary>
		public string TablePosition { get; private set; }

		public ServerMapDB(ICoreAPI coreApi) : base(coreApi.World.Logger)
		{
			this.coreApi = coreApi;
		}

		public override void OnOpened()
		{
			// TODO error if not server
			base.OnOpened();

			// Covering index for id enumerations ("SELECT position FROM mappiece").
			// Without it, SQLite must read every map piece data page of a potentially
			// multi-gigabyte table just to list positions: on a large production table
			// this froze the server main thread for ~28 seconds ("A tick took 27972ms")
			// on the first table touch after every restart. The index is a few MB and
			// makes the id cache load a sub-second index scan. It is created here (not
			// in CreateTablesIfNotExists) so it is also added to existing databases; the
			// first open of a large existing table pays a one-time index build.
			if (coreApi.Side == EnumAppSide.Server)
			{
				using SqliteCommand createPositionIndexCmd = sqliteConn.CreateCommand();
				createPositionIndexCmd.CommandText = "CREATE INDEX IF NOT EXISTS idx_mappiece_position ON mappiece(position);";
				createPositionIndexCmd.ExecuteNonQuery();
			}
			else
			{
				// Client side: PlayerMapDbReader opens the player's own (game-owned)
				// map database. The same covering index makes the upload session-start
				// id scan fast (the game's own map writes maintain it transparently).
				// That connection is read-only, so the index is created through a separate
				// short-lived writable one. Best effort: if the database is locked or
				// write protected, keep the slow scan instead of failing. The timeout
				// only limits the wait for a lock (this is the client main thread), not
				// the one-time index build.
				try
				{
					SqliteConnectionStringBuilder connectionString = new()
					{
						DataSource = databaseFileName,
						Mode = SqliteOpenMode.ReadWrite,
						Pooling = false,
						DefaultTimeout = 1
					};
					using SqliteConnection writableConn = new(connectionString.ToString());
					writableConn.Open();
					using SqliteCommand createPositionIndexCmd = writableConn.CreateCommand();
					createPositionIndexCmd.CommandText = "CREATE INDEX IF NOT EXISTS idx_mappiece_position ON mappiece(position);";
					createPositionIndexCmd.ExecuteNonQuery();
				}
				catch (Exception ex)
				{
					coreApi.Logger.Debug($"{CartographyTableConstants.MAP_EVENT} Could not create the mappiece position index on the local map database ({ex.Message}), falling back to the slow id scan");
				}
			}

			getAllMapPiecesCmd = sqliteConn.CreateCommand();
			getAllMapPiecesCmd.CommandText = "SELECT position, data FROM mappiece";
			getAllMapPiecesCmd.Prepare();

			// Position-only enumeration: callers that only need ids must not load every
			// map piece data blob just to throw it away again.
			getAllMapPieceIdsCmd = sqliteConn.CreateCommand();
			getAllMapPieceIdsCmd.CommandText = "SELECT position FROM mappiece";
			getAllMapPieceIdsCmd.Prepare();

			getMapPieceWithPosCmd = sqliteConn.CreateCommand();
			getMapPieceWithPosCmd.CommandText = "SELECT position, data FROM mappiece WHERE position=@pos";
			getMapPieceWithPosCmd.Parameters.Add("@pos", SqliteType.Integer, 1);
			getMapPieceWithPosCmd.Prepare();

			if (coreApi.Side == EnumAppSide.Server)
			{
				// Load the id cache once, when the database is opened. Never inside the
				// per-packet upload path.
				LoadKnownMapPieceIds();

				using (SqliteCommand getTablePositionCmd = sqliteConn.CreateCommand())
				{
					getTablePositionCmd.CommandText = "SELECT position FROM tableposition";
					TablePosition = getTablePositionCmd.ExecuteScalar() as string;
				}

				setPlayerExploredMapPieceCmd = sqliteConn.CreateCommand();
				setPlayerExploredMapPieceCmd.CommandText = "INSERT OR IGNORE INTO playerchunkmapping (position, playerId) VALUES (@pos, @uid)";
				setPlayerExploredMapPieceCmd.Parameters.Add("@uid", SqliteType.Text);
				setPlayerExploredMapPieceCmd.Parameters.Add("@pos", SqliteType.Integer, 1);
				setPlayerExploredMapPieceCmd.Prepare();

				// Stage 2: keyset-paged variant of the new-pieces query, so a download
				// session never has to load all unmapped pieces into memory at once.
				getNewMapPiecesForPlayerPageCmd = sqliteConn.CreateCommand();
				getNewMapPiecesForPlayerPageCmd.CommandText = @"
                    SELECT m.position, m.data
                    FROM mappiece m
                    LEFT JOIN playerchunkmapping p ON m.position = p.position AND p.playerId = @uid
                    WHERE p.playerId IS NULL AND m.position > @lastPos AND m.data IS NOT NULL
                    ORDER BY m.position
                    LIMIT @limit";
				getNewMapPiecesForPlayerPageCmd.Parameters.Add("@uid", SqliteType.Text);
				getNewMapPiecesForPlayerPageCmd.Parameters.Add("@lastPos", SqliteType.Integer, 1);
				getNewMapPiecesForPlayerPageCmd.Parameters.Add("@limit", SqliteType.Integer, 1);
				getNewMapPiecesForPlayerPageCmd.Prepare();

				getNewMapPiecesForPlayerCmd = sqliteConn.CreateCommand();
				getNewMapPiecesForPlayerCmd.CommandText = @"
                    SELECT m.position, m.data 
                    FROM mappiece m 
                    LEFT JOIN playerchunkmapping p ON m.position = p.position AND p.playerId = @uid
                    WHERE p.playerId IS NULL";
				getNewMapPiecesForPlayerCmd.Parameters.Add("@uid", SqliteType.Text);
				getNewMapPiecesForPlayerCmd.Prepare();

				createWaypointsCmd = sqliteConn.CreateCommand();
				createWaypointsCmd.CommandText = "INSERT OR IGNORE INTO sharedwaypoints (guid, parentGuid, owningPlayerUid, position, title, icon, color, pinned, lastUpdated, deleted) VALUES (@guid, @parentGuid, @owningPlayerUid, @position, @title, @icon, @color, @pinned, @lastUpdated, 0)";
				createWaypointsCmd.Parameters.Add("@guid", SqliteType.Text);
				createWaypointsCmd.Parameters.Add("@parentGuid", SqliteType.Text);
				createWaypointsCmd.Parameters.Add("@owningPlayerUid", SqliteType.Text);
				createWaypointsCmd.Parameters.Add("@position", SqliteType.Text);
				createWaypointsCmd.Parameters.Add("@title", SqliteType.Text);
				createWaypointsCmd.Parameters.Add("@icon", SqliteType.Text);
				createWaypointsCmd.Parameters.Add("@color", SqliteType.Integer, 1);
				createWaypointsCmd.Parameters.Add("@pinned", SqliteType.Integer, 1);
				createWaypointsCmd.Parameters.Add("@lastUpdated", SqliteType.Integer, 1);
				createWaypointsCmd.Prepare();

				updateWaypointsCmd = sqliteConn.CreateCommand();
				updateWaypointsCmd.CommandText = "UPDATE sharedwaypoints SET title=@title, icon=@icon, color=@color, pinned=@pinned, lastUpdated=@lastUpdated WHERE guid=@guid OR parentGuid=@guid";
				updateWaypointsCmd.Parameters.Add("@guid", SqliteType.Text);
				updateWaypointsCmd.Parameters.Add("@title", SqliteType.Text);
				updateWaypointsCmd.Parameters.Add("@icon", SqliteType.Text);
				updateWaypointsCmd.Parameters.Add("@color", SqliteType.Integer, 1);
				updateWaypointsCmd.Parameters.Add("@pinned", SqliteType.Integer, 1);
				updateWaypointsCmd.Parameters.Add("@lastUpdated", SqliteType.Integer, 1);
				updateWaypointsCmd.Prepare();

				getPlayerWaypointsCmd = sqliteConn.CreateCommand();
				getPlayerWaypointsCmd.CommandText = "SELECT * FROM sharedwaypoints WHERE owningPlayerUid=@owningPlayerUid AND deleted=0";
				getPlayerWaypointsCmd.Parameters.Add("@owningPlayerUid", SqliteType.Text);
				getPlayerWaypointsCmd.Prepare();

				getMatchingWaypointCmd = sqliteConn.CreateCommand();
				getMatchingWaypointCmd.CommandText = "SELECT * FROM sharedwaypoints WHERE owningPlayerUid!=@owningPlayerUid AND deleted=0 AND parentGuid IS NULL AND title=@title AND position=@position AND icon=@icon AND pinned=@pinned";
				getMatchingWaypointCmd.Parameters.Add("@owningPlayerUid", SqliteType.Text);
				getMatchingWaypointCmd.Parameters.Add("@position", SqliteType.Text);
				getMatchingWaypointCmd.Parameters.Add("@title", SqliteType.Text);
				getMatchingWaypointCmd.Parameters.Add("@icon", SqliteType.Text);
				getMatchingWaypointCmd.Parameters.Add("@color", SqliteType.Integer, 1);
				getMatchingWaypointCmd.Parameters.Add("@pinned", SqliteType.Integer, 1);
				getMatchingWaypointCmd.Prepare();

				setDeletedWaypointsCmd = sqliteConn.CreateCommand();
				setDeletedWaypointsCmd.CommandText = "UPDATE sharedwaypoints SET deleted=1, lastUpdated=@lastUpdated WHERE guid=@guid OR parentGuid=@guid";
				setDeletedWaypointsCmd.Parameters.Add("@guid", SqliteType.Text);
				setDeletedWaypointsCmd.Parameters.Add("@lastUpdated", SqliteType.Integer, 1);
				setDeletedWaypointsCmd.Prepare();

				getNewWaypointsForPlayerCmd = sqliteConn.CreateCommand();
				getNewWaypointsForPlayerCmd.CommandText = @"SELECT * FROM sharedwaypoints sw 
					WHERE parentGuid IS NULL
					AND owningPlayerUid != @owningPlayerUid
					AND deleted = 0
					AND NOT EXISTS (
						SELECT 1 
						FROM sharedwaypoints child
						WHERE child.parentGuid = sw.guid
						AND child.owningPlayerUid = @owningPlayerUid
					)";
				getNewWaypointsForPlayerCmd.Parameters.Add("@owningPlayerUid", SqliteType.Text);
				getNewWaypointsForPlayerCmd.Prepare();

				getUpdatedWaypointsForPlayerCmd = sqliteConn.CreateCommand();
				getUpdatedWaypointsForPlayerCmd.CommandText = "SELECT * FROM sharedwaypoints WHERE owningPlayerUid=@owningPlayerUid AND deleted=0 AND lastUpdated > @lastUpdated";
				getUpdatedWaypointsForPlayerCmd.Parameters.Add("@owningPlayerUid", SqliteType.Text);
				getUpdatedWaypointsForPlayerCmd.Parameters.Add("@lastUpdated", SqliteType.Integer, 1);
				getUpdatedWaypointsForPlayerCmd.Prepare();

				getDeletedWaypointsForPlayerCmd = sqliteConn.CreateCommand();
				getDeletedWaypointsForPlayerCmd.CommandText = "SELECT * FROM sharedwaypoints WHERE owningPlayerUid=@owningPlayerUid AND deleted=1 AND lastUpdated > @lastUpdated";
				getDeletedWaypointsForPlayerCmd.Parameters.Add("@owningPlayerUid", SqliteType.Text);
				getDeletedWaypointsForPlayerCmd.Parameters.Add("@lastUpdated", SqliteType.Integer, 1);
				getDeletedWaypointsForPlayerCmd.Prepare();

				getWaypointsToDeleteCmd = sqliteConn.CreateCommand();
				getWaypointsToDeleteCmd.CommandText = "SELECT * FROM sharedwaypoints WHERE (guid=@guid OR parentGuid=@guid) AND deleted=0";
				getWaypointsToDeleteCmd.Parameters.Add("@guid", SqliteType.Text);
				getWaypointsToDeleteCmd.Prepare();
			}
		}

		protected override void CreateTablesIfNotExists(SqliteConnection sqliteConn)
		{
			// TODO error if not server
			base.CreateTablesIfNotExists(sqliteConn);

			if (coreApi.Side == EnumAppSide.Server)
			{
				using SqliteCommand sqliteCommand3 = sqliteConn.CreateCommand();
				sqliteCommand3.CommandText = "CREATE TABLE IF NOT EXISTS playerchunkmapping (playerId text NOT NULL, position integer NOT NULL, PRIMARY KEY (playerId, position));";
				sqliteCommand3.ExecuteNonQuery();

				using SqliteCommand sqliteCommand4 = sqliteConn.CreateCommand();
				sqliteCommand4.CommandText = "CREATE INDEX IF NOT EXISTS idx_playerchunkmapping ON playerchunkmapping(playerId);";
				sqliteCommand4.ExecuteNonQuery();

				using SqliteCommand sqliteCommand5 = sqliteConn.CreateCommand();
				sqliteCommand5.CommandText = "CREATE TABLE IF NOT EXISTS sharedwaypoints (guid text NOT NULL, parentGuid text, owningPlayerUid text NOT NULL, position text NOT NULL, title text NOT NULL, icon text NOT NULL, color integer NOT NULL, pinned integer NOT NULL, deleted integer NOT NULL, lastUpdated integer NOT NULL, PRIMARY KEY (guid));";
				sqliteCommand5.ExecuteNonQuery();

				using SqliteCommand sqliteCommand6 = sqliteConn.CreateCommand();
				sqliteCommand6.CommandText = "CREATE TABLE IF NOT EXISTS tableposition (position text NOT NULL);";
				sqliteCommand6.ExecuteNonQuery();
			}
		}

		internal static FastVec2i ChunkIdToFastVect2i(ulong chunkId)
		{

			int x = (int)(chunkId & 0x7FFFFFF);           // Lower 27 bits
			int z = (int)((chunkId >> 27) & 0x7FFFFFF);   // Upper 27 bits

			// Sign extend for negative values (27-bit to 32-bit)
			if ((x & 0x4000000) != 0)  // If bit 26 is set (negative)
				x |= unchecked((int)0xF8000000);  // Set upper bits to 1

			if ((z & 0x4000000) != 0)  // If bit 26 is set (negative)
				z |= unchecked((int)0xF8000000);  // Set upper bits to 1

			return new FastVec2i(x, z);
		}

		public Dictionary<FastVec2i, MapPieceDB> GetAllMapPieces()
		{
			var pieces = new Dictionary<FastVec2i, MapPieceDB>();
			using var sqlite_datareader = getAllMapPiecesCmd.ExecuteReader();
			while (sqlite_datareader.Read())
			{
				object data = sqlite_datareader["data"];
				ulong chunkId = Convert.ToUInt64(sqlite_datareader["position"]);
				if (data == null || data == DBNull.Value) continue;

                if (data is not byte[] bytes)
                    continue;

                pieces.Add(ChunkIdToFastVect2i(chunkId), SerializerUtil.Deserialize<MapPieceDB>(bytes));
			}

			return pieces;
		}

		public Dictionary<FastVec2i, MapPieceDB> GetMapPiecesFromPositions(List<FastVec2i> chunkCoords)
		{
			Dictionary<FastVec2i, MapPieceDB> pieces = new Dictionary<FastVec2i, MapPieceDB>();
			if (chunkCoords == null || chunkCoords.Count == 0)
			{
				return pieces;
			}

			// Batched lookup: one query per group of positions instead of one query per
			// position. Callers can pass hundreds of thousands of positions (e.g. the
			// client preparing an upload of a fully explored map).
			const int maxParametersPerQuery = 256;
			for (int offset = 0; offset < chunkCoords.Count; offset += maxParametersPerQuery)
			{
				int count = Math.Min(maxParametersPerQuery, chunkCoords.Count - offset);
				var parameters = new string[count];
				using SqliteCommand cmd = sqliteConn.CreateCommand();
				for (int i = 0; i < count; i++)
				{
					parameters[i] = "@pos" + i;
					cmd.Parameters.AddWithValue(parameters[i], chunkCoords[offset + i].ToChunkIndex());
				}
				cmd.CommandText = $"SELECT position, data FROM mappiece WHERE position IN ({string.Join(",", parameters)})";

				using SqliteDataReader sqliteDataReader = cmd.ExecuteReader();
				while (sqliteDataReader.Read())
				{
					object data = sqliteDataReader["data"];
					ulong chunkId = Convert.ToUInt64(sqliteDataReader["position"]);
					if (data == null || data == DBNull.Value) continue;

					if (data is not byte[] bytes)
						continue;

					pieces.Add(ChunkIdToFastVect2i(chunkId), SerializerUtil.Deserialize<MapPieceDB>(bytes));
				}
			}

			return pieces;
		}

		/// <summary>
		/// Loads all existing map piece ids into the in-memory id cache. Only run once,
		/// when the database is opened (or after a repair/wipe). Never call this from the
		/// per-packet upload path.
		/// </summary>
		private void LoadKnownMapPieceIds()
		{
			knownMapPieceIds.Clear();
			using var reader = getAllMapPieceIdsCmd.ExecuteReader();
			while (reader.Read())
			{
				knownMapPieceIds.Add(Convert.ToUInt64(reader["position"]));
			}
			KsCartographyTableModSystem.DebugLog(coreApi, $"Loaded {knownMapPieceIds.Count} existing map piece ids into id cache");
		}

		/// <summary>
		/// Registers the given positions in the in-memory id cache. Only call this after the
		/// pieces were successfully committed to the database (SetMapPieces commits as a
		/// single transaction, so a returning call means the whole batch succeeded).
		/// </summary>
		public void RegisterMapPieces(IEnumerable<FastVec2i> positions)
		{
			foreach (FastVec2i position in positions)
			{
				knownMapPieceIds.Add(position.ToChunkIndex());
			}
		}

		/// <summary>
		/// Snapshot of the ids currently known to be stored in the database, without
		/// touching SQLite. Used to refresh the block entity state once per upload session
		/// instead of after every packet.
		/// </summary>
		public List<ulong> GetKnownMapPieceIds()
		{
			return [.. knownMapPieceIds];
		}

		public List<FastVec2i> GetAllMapPiecesIds()
		{
			var ids = new List<FastVec2i>();
			using var sqlite_datareader = getAllMapPieceIdsCmd.ExecuteReader();
			while (sqlite_datareader.Read())
			{
				ulong chunkId = Convert.ToUInt64(sqlite_datareader["position"]);

				ids.Add(ChunkIdToFastVect2i(chunkId));
			}

			return ids;
		}

		public int GetMapPieceCount()
		{
			using var cmd = sqliteConn.CreateCommand();
			cmd.CommandText = "SELECT COUNT(*) FROM mappiece";
			return Convert.ToInt32(cmd.ExecuteScalar());
		}

		public void SetMapPiecesForPlayer(Dictionary<FastVec2i, MapPieceDB> pieces, IPlayer player)
		{
			using (SqliteTransaction sqliteTransaction = sqliteConn.BeginTransaction())
			{
				setPlayerExploredMapPieceCmd.Transaction = sqliteTransaction;
				foreach (KeyValuePair<FastVec2i, MapPieceDB> piece in pieces)
				{
					var chunkIndex = piece.Key.ToChunkIndex();
					setPlayerExploredMapPieceCmd.Parameters["@pos"].Value = chunkIndex;
					setPlayerExploredMapPieceCmd.Parameters["@uid"].Value = player.PlayerUID;
					setPlayerExploredMapPieceCmd.ExecuteNonQuery();
				}

				sqliteTransaction.Commit();
			}
		}

		public Dictionary<FastVec2i, MapPieceDB> GetNewMapPiecesForPlayer(IPlayer player)
		{
			Dictionary<FastVec2i, MapPieceDB> pieces = [];

			getNewMapPiecesForPlayerCmd.Parameters["@uid"].Value = player.PlayerUID;
			using (var reader = getNewMapPiecesForPlayerCmd.ExecuteReader())
			{
				while (reader.Read())
				{
					ulong chunkId = Convert.ToUInt64(reader["position"]);
					object data = reader["data"];
					if (data == null) continue;

					pieces[ChunkIdToFastVect2i(chunkId)] = SerializerUtil.Deserialize<MapPieceDB>(data as byte[]);
				}
			}

			return pieces;
		}

		/// <summary>
		/// Stage 2: keyset-paged variant of GetNewMapPiecesForPlayer. Returns at most
		/// <paramref name="limit"/> pieces the player has not yet downloaded, ordered
		/// by position, starting after <paramref name="lastPosition"/>. Download
		/// sessions call this repeatedly while the transfer runs instead of loading
		/// every unmapped piece into memory at session start. Sent pieces are recorded
		/// in playerchunkmapping as usual, so interrupted transfers resume where they
		/// stopped without any extra state.
		/// </summary>
		public MapPiecePage GetNewMapPiecesForPlayerPage(IPlayer player, ulong lastPosition, int limit)
		{
			Dictionary<FastVec2i, MapPieceDB> pieces = [];
			ulong lastChunkId = lastPosition;
			int rows = 0;

			getNewMapPiecesForPlayerPageCmd.Parameters["@uid"].Value = player.PlayerUID;
			getNewMapPiecesForPlayerPageCmd.Parameters["@lastPos"].Value = lastPosition;
			getNewMapPiecesForPlayerPageCmd.Parameters["@limit"].Value = limit;
			using (var reader = getNewMapPiecesForPlayerPageCmd.ExecuteReader())
			{
				while (reader.Read())
				{
					ulong chunkId = Convert.ToUInt64(reader["position"]);
					object data = reader["data"];
					if (data == null) continue;

					pieces[ChunkIdToFastVect2i(chunkId)] = SerializerUtil.Deserialize<MapPieceDB>(data as byte[]);
					lastChunkId = chunkId;
					rows++;
				}
			}

			return new MapPiecePage(pieces, lastChunkId, hasMore: rows == limit);
		}

		/// <summary>
		/// Returns how many waypoints were really stored: the ones already in the table are
		/// ignored, including those marked as deleted, which are still on some players' maps.
		/// </summary>
		public int CreateWaypoints(List<CartographyWaypoint> waypoints)
		{
			int created = 0;
            using SqliteTransaction sqliteTransaction = sqliteConn.BeginTransaction();
            createWaypointsCmd.Transaction = sqliteTransaction;
            foreach (CartographyWaypoint waypoint in waypoints)
            {
                KsCartographyTableModSystem.DebugLog(coreApi, $"INSERTING guid={waypoint.Guid}, title={waypoint.Title}, parentGuid={waypoint.ParentGuid ?? "null"}");
                createWaypointsCmd.Parameters["@guid"].Value = waypoint.Guid;
                createWaypointsCmd.Parameters["@parentGuid"].Value = string.IsNullOrEmpty(waypoint.ParentGuid) ? DBNull.Value : waypoint.ParentGuid;
                createWaypointsCmd.Parameters["@owningPlayerUid"].Value = waypoint.OwningPlayerUid;
                createWaypointsCmd.Parameters["@position"].Value = $"{waypoint.Position.X},{waypoint.Position.Y},{waypoint.Position.Z}";
                createWaypointsCmd.Parameters["@title"].Value = waypoint.Title;
                createWaypointsCmd.Parameters["@icon"].Value = waypoint.Icon;
                createWaypointsCmd.Parameters["@color"].Value = waypoint.Color;
                createWaypointsCmd.Parameters["@pinned"].Value = waypoint.Pinned;
                createWaypointsCmd.Parameters["@lastUpdated"].Value = ((DateTimeOffset)waypoint.LastUpdated.ToUniversalTime()).ToUnixTimeMilliseconds();
                created += createWaypointsCmd.ExecuteNonQuery();
            }

            sqliteTransaction.Commit();
            return created;
        }

		public void UpdateWaypoints(List<CartographyWaypoint> waypoints)
		{
			using (SqliteTransaction sqliteTransaction = sqliteConn.BeginTransaction())
			{
				updateWaypointsCmd.Transaction = sqliteTransaction;
				foreach (CartographyWaypoint waypoint in waypoints)
				{
            		KsCartographyTableModSystem.DebugLog(coreApi, $"UPDATING guid={waypoint.Guid}, title={waypoint.Title}, parentGuid={waypoint.ParentGuid ?? "null"}");
					updateWaypointsCmd.Parameters["@guid"].Value = string.IsNullOrEmpty(waypoint.ParentGuid) ? waypoint.Guid : waypoint.ParentGuid;
					updateWaypointsCmd.Parameters["@title"].Value = waypoint.Title;
					updateWaypointsCmd.Parameters["@icon"].Value = waypoint.Icon;
					updateWaypointsCmd.Parameters["@color"].Value = waypoint.Color;
					updateWaypointsCmd.Parameters["@pinned"].Value = waypoint.Pinned;
					updateWaypointsCmd.Parameters["@lastUpdated"].Value = ((DateTimeOffset)DateTime.Now.ToUniversalTime()).ToUnixTimeMilliseconds();
					updateWaypointsCmd.ExecuteNonQuery();
				}

				sqliteTransaction.Commit();
			}
		}

		public List<CartographyWaypoint> GetPlayerSharedWaypoints(IPlayer player)
		{
			List<CartographyWaypoint> waypoints = [];

			getPlayerWaypointsCmd.Parameters["@owningPlayerUid"].Value = player.PlayerUID;
			using (var reader = getPlayerWaypointsCmd.ExecuteReader())
			{
				while (reader.Read())
				{
					waypoints.Add(new CartographyWaypoint(
						reader["guid"].ToString(),
						reader["parentGuid"] != DBNull.Value ? reader["parentGuid"].ToString() : null,
						reader["owningPlayerUid"].ToString(),
						reader["title"].ToString(),
						reader["icon"].ToString(),
						reader["position"].ToString(),
						Convert.ToInt64(reader["color"]),
						Convert.ToInt64(reader["pinned"]),
						Convert.ToInt64(reader["deleted"]),
						Convert.ToInt64(reader["lastUpdated"])
					));
				}
			}

			return waypoints;
		}

		public List<CartographyWaypoint> GetNewWaypointsForPlayer(IPlayer player)
		{
			List<CartographyWaypoint> waypoints = [];

			getNewWaypointsForPlayerCmd.Parameters["@owningPlayerUid"].Value = player.PlayerUID;
			using (var reader = getNewWaypointsForPlayerCmd.ExecuteReader())
			{
				while (reader.Read())
				{
					waypoints.Add(new CartographyWaypoint(
						reader["guid"].ToString(),
						reader["parentGuid"] != DBNull.Value ? reader["parentGuid"].ToString() : null,
						reader["owningPlayerUid"].ToString(),
						reader["title"].ToString(),
						reader["icon"].ToString(),
						reader["position"].ToString(),
						Convert.ToInt64(reader["color"]),
						Convert.ToInt64(reader["pinned"]),
						Convert.ToInt64(reader["deleted"]),
						Convert.ToInt64(reader["lastUpdated"])
					));
				}
			}

			return waypoints;
		}

		public List<CartographyWaypoint> GetUpdatedWaypointsForPlayer(IPlayer player, DateTime lastUpdated)
		{
			List<CartographyWaypoint> waypoints = [];

			getUpdatedWaypointsForPlayerCmd.Parameters["@owningPlayerUid"].Value = player.PlayerUID;
			getUpdatedWaypointsForPlayerCmd.Parameters["@lastUpdated"].Value = ((DateTimeOffset)lastUpdated.ToUniversalTime()).ToUnixTimeMilliseconds();
			using (var reader = getUpdatedWaypointsForPlayerCmd.ExecuteReader())
			{
				while (reader.Read())
				{
					waypoints.Add(new CartographyWaypoint(
						reader["guid"].ToString(),
						reader["parentGuid"] != DBNull.Value ? reader["parentGuid"].ToString() : null,
						reader["owningPlayerUid"].ToString(),
						reader["title"].ToString(),
						reader["icon"].ToString(),
						reader["position"].ToString(),
						Convert.ToInt64(reader["color"]),
						Convert.ToInt64(reader["pinned"]),
						Convert.ToInt64(reader["deleted"]),
						Convert.ToInt64(reader["lastUpdated"])
					));
				}
			}

			return waypoints;
		}

		public List<CartographyWaypoint> GetDeletedWaypointsForPlayer(IPlayer player, DateTime lastUpdated)
		{
			List<CartographyWaypoint> waypoints = [];

			getDeletedWaypointsForPlayerCmd.Parameters["@owningPlayerUid"].Value = player.PlayerUID;
			getDeletedWaypointsForPlayerCmd.Parameters["@lastUpdated"].Value = ((DateTimeOffset)lastUpdated.ToUniversalTime()).ToUnixTimeMilliseconds();
			using (var reader = getDeletedWaypointsForPlayerCmd.ExecuteReader())
			{
				while (reader.Read())
				{
					waypoints.Add(new CartographyWaypoint(
						reader["guid"].ToString(),
						reader["parentGuid"] != DBNull.Value ? reader["parentGuid"].ToString() : null,
						reader["owningPlayerUid"].ToString(),
						reader["title"].ToString(),
						reader["icon"].ToString(),
						reader["position"].ToString(),
						Convert.ToInt64(reader["color"]),
						Convert.ToInt64(reader["pinned"]),
						Convert.ToInt64(reader["deleted"]),
						Convert.ToInt64(reader["lastUpdated"])
					));
				}
			}

			return waypoints;
		}

		public CartographyWaypoint GetMatchingWaypoint(CartographyWaypoint waypoint)
		{
			CartographyWaypoint matchingWaypoint = null;

			getMatchingWaypointCmd.Parameters["@owningPlayerUid"].Value = waypoint.OwningPlayerUid;
			getMatchingWaypointCmd.Parameters["@position"].Value = $"{waypoint.Position.X},{waypoint.Position.Y},{waypoint.Position.Z}";
			getMatchingWaypointCmd.Parameters["@title"].Value = waypoint.Title;
			getMatchingWaypointCmd.Parameters["@icon"].Value = waypoint.Icon;
			getMatchingWaypointCmd.Parameters["@pinned"].Value = waypoint.Pinned;
			using (var reader = getMatchingWaypointCmd.ExecuteReader())
			{
				while (reader.Read())
				{
					matchingWaypoint = new CartographyWaypoint(
						reader["guid"].ToString(),
						reader["parentGuid"] != DBNull.Value ? reader["parentGuid"].ToString() : null,
						reader["owningPlayerUid"].ToString(),
						reader["title"].ToString(),
						reader["icon"].ToString(),
						reader["position"].ToString(),
						Convert.ToInt64(reader["color"]),
						Convert.ToInt64(reader["pinned"]),
						Convert.ToInt64(reader["deleted"]),
						Convert.ToInt64(reader["lastUpdated"])
					);
				}
			}

			return matchingWaypoint;
		}

		public void SetTablePosition(string position)
		{
			using SqliteTransaction sqliteTransaction = sqliteConn.BeginTransaction();
			using SqliteCommand cmd = sqliteConn.CreateCommand();
			cmd.Transaction = sqliteTransaction;
			cmd.CommandText = "DELETE FROM tableposition";
			cmd.ExecuteNonQuery();
			if (position != null)
			{
				cmd.CommandText = "INSERT INTO tableposition (position) VALUES (@position)";
				cmd.Parameters.AddWithValue("@position", position);
				cmd.ExecuteNonQuery();
			}
			sqliteTransaction.Commit();
			TablePosition = position;
		}

		/// <summary>
		/// Adds everything stored in another map database to this one. What is already here
		/// is kept, and the other database is not changed.
		/// </summary>
		public void CopyFrom(string path)
		{
			using SqliteCommand cmd = sqliteConn.CreateCommand();
			// Copying a large map can take longer than the default timeout.
			cmd.CommandTimeout = 0;
			cmd.CommandText = "ATTACH DATABASE @path AS source";
			cmd.Parameters.AddWithValue("@path", path);
			cmd.ExecuteNonQuery();
			cmd.Parameters.Clear();
			try
			{
				using SqliteTransaction sqliteTransaction = sqliteConn.BeginTransaction();
				cmd.Transaction = sqliteTransaction;
				foreach ((string table, string columns) in new[]
				{
					("mappiece", "position, data"),
					("playerchunkmapping", "playerId, position"),
					("sharedwaypoints", "guid, parentGuid, owningPlayerUid, position, title, icon, color, pinned, deleted, lastUpdated")
				})
				{
					// Early 2.0 builds did not create all the tables.
					cmd.CommandText = $"SELECT COUNT(*) FROM source.sqlite_master WHERE type='table' AND name='{table}'";
					if (Convert.ToInt32(cmd.ExecuteScalar()) == 0) continue;

					cmd.CommandText = $"INSERT OR IGNORE INTO main.{table} ({columns}) SELECT {columns} FROM source.{table}";
					cmd.ExecuteNonQuery();
				}
				sqliteTransaction.Commit();
			}
			finally
			{
				cmd.Transaction = null;
				cmd.CommandText = "DETACH DATABASE source";
				cmd.ExecuteNonQuery();
			}
			LoadKnownMapPieceIds();
		}

		public void Wipe()
		{
			Purge();

			// Keep the in-memory id cache consistent with the wiped table.
			if (coreApi.Side == EnumAppSide.Server)
			{
				knownMapPieceIds.Clear();
			}

			using SqliteCommand sqliteCommand1 = sqliteConn.CreateCommand();
			sqliteCommand1.CommandText = "delete FROM playerchunkmapping";
			sqliteCommand1.ExecuteNonQuery();

			using SqliteCommand sqliteCommand2 = sqliteConn.CreateCommand();
			sqliteCommand2.CommandText = "delete FROM sharedwaypoints";
			sqliteCommand2.ExecuteNonQuery();
		}

        internal void DeleteWaypoints(List<CartographyWaypoint> deletedWaypoints)
        {
            using SqliteTransaction sqliteTransaction = sqliteConn.BeginTransaction();
            setDeletedWaypointsCmd.Transaction = sqliteTransaction;
            foreach (CartographyWaypoint waypoint in deletedWaypoints)
            {
				setDeletedWaypointsCmd.Parameters["@guid"].Value = string.IsNullOrEmpty(waypoint.ParentGuid) ? waypoint.Guid : waypoint.ParentGuid;
				setDeletedWaypointsCmd.Parameters["@lastUpdated"].Value = ((DateTimeOffset)DateTime.Now.ToUniversalTime()).ToUnixTimeMilliseconds();
                setDeletedWaypointsCmd.ExecuteNonQuery();
            }

            sqliteTransaction.Commit();
        }

        internal int GetSharedWaypointsCount()
        {
			using var cmd = sqliteConn.CreateCommand();
			cmd.CommandText = "SELECT COUNT(*) FROM sharedwaypoints WHERE parentGuid IS NULL AND deleted=0";
			return Convert.ToInt32(cmd.ExecuteScalar());
        }

        internal List<Vec3d> GetPalantirWaypointPositions()
        {
			using var cmd = sqliteConn.CreateCommand();
			cmd.CommandText = "SELECT * FROM sharedwaypoints WHERE parentGuid IS NULL AND icon='palantir-manual' AND deleted=0";
			List<Vec3d> waypointPositions = [];

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var positionParts = reader["position"].ToString().Split(',');
                
                waypointPositions.Add(new Vec3d(
                    double.Parse(positionParts[0]),
                    double.Parse(positionParts[1]),
                    double.Parse(positionParts[2])
                ));
            }
                
			return waypointPositions;
        }

        internal List<CartographyWaypoint> GetWaypointsToDelete(List<string> deletedWaypointIds)
        {
			List<CartographyWaypoint> waypoints = [];

			foreach (string guid in deletedWaypointIds)
			{
				if (!string.IsNullOrEmpty(guid))
				{
					getWaypointsToDeleteCmd.Parameters["@guid"].Value = guid;
					using var reader = getWaypointsToDeleteCmd.ExecuteReader();
					while (reader.Read())
					{
						waypoints.Add(new CartographyWaypoint(
							reader["guid"].ToString(),
							reader["parentGuid"] != DBNull.Value ? reader["parentGuid"].ToString() : null,
							reader["owningPlayerUid"].ToString(),
							reader["title"].ToString(),
							reader["icon"].ToString(),
							reader["position"].ToString(),
							Convert.ToInt64(reader["color"]),
							Convert.ToInt64(reader["pinned"]),
							Convert.ToInt64(reader["deleted"]),
							Convert.ToInt64(reader["lastUpdated"])
						));
					}
				}
            }

			return waypoints;
        }

		private void DisposeAllCmds()
		{			
			getAllMapPiecesCmd?.Dispose();
			getAllMapPieceIdsCmd?.Dispose();
			setPlayerExploredMapPieceCmd?.Dispose();
			getNewMapPiecesForPlayerCmd?.Dispose();
			getNewMapPiecesForPlayerPageCmd?.Dispose();
			getMapPieceWithPosCmd?.Dispose();
			createWaypointsCmd?.Dispose();
			updateWaypointsCmd?.Dispose();
			getPlayerWaypointsCmd?.Dispose();
			getMatchingWaypointCmd?.Dispose();
			setDeletedWaypointsCmd?.Dispose();
			getNewWaypointsForPlayerCmd?.Dispose();
			getUpdatedWaypointsForPlayerCmd?.Dispose();
			getDeletedWaypointsForPlayerCmd?.Dispose();
			getWaypointsToDeleteCmd?.Dispose();
		}

		public override void Close()
		{
			DisposeAllCmds();
			base.Close();
		}
		
		public override void Dispose()
		{			
			DisposeAllCmds();
			base.Dispose();
		}
    }
}