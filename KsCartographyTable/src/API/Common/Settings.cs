using System;
using System.IO;
using Vintagestory.API.Common;

namespace Kaisentlaia.KsCartographyTableMod.API.Common
{

    /// <summary>
    /// Represents the settings.json file structure.
    /// </summary>
    internal class SettingsFile
    {
        public bool ImmersiveMode { get; set; } = false;
        /// <summary>
        /// Legacy setting from 2.0.4. Kept for config compatibility, but real transfer
        /// sessions (2.0.5+) batch by the serialized byte budget (TargetPacketBytes)
        /// exclusively: a piece-count limit can never make packets safe (map pieces
        /// vary hugely in serialized size) and, with byte-aware batching in place,
        /// it can only throttle transfers - low leftover values from 2.0.4-era crash
        /// workarounds (e.g. 1) used to collapse transfers to one piece per batch.
        /// </summary>
        public int ChunksPerPacket { get; set; } = 25;
        /// <summary>
        /// Soft upper bound for the serialized size of one map sync packet, in bytes.
        /// The vanilla survival-mode hard limit is 1,000,000 bytes per packet
        /// (TcpNetConnection.SetLengthLimit); larger packets get the client disconnected
        /// ("too large packet of N bytes received"). The default of 512 KiB leaves 2x
        /// headroom. A batch is flushed when either ChunksPerPacket or this budget is hit.
        /// </summary>
        public int TargetPacketBytes { get; set; } = 524288;
        /// <summary>
        /// How many map batches may be in flight (sent but not yet acknowledged by the
        /// receiving side) during a transfer session. More in-flight batches mean more
        /// throughput on high-latency connections; the receiving side still paces the
        /// transfer through its acks, so it can never queue more than this many batches.
        /// </summary>
        public int MaxInFlightPackets { get; set; } = 3;
        /// <summary>
        /// Legacy setting, no longer used: transfers are paced by the acks of the
        /// receiving side. Kept for config compatibility.
        /// </summary>
        public double PacketDelay { get; set; } = 0.2;
        public bool VerboseDebug { get; set; } = false;
        public bool WaypointUpload { get; set; } = true;
        public bool WaypointDownload { get; set; } = true;
    }
    public static class Settings
    {
        private static SettingsFile SettingsFile { get; set; }
        public static bool ImmersiveMode { 
            get { return SettingsFile.ImmersiveMode; } 
            set { SettingsFile.ImmersiveMode = value; Save(); } 
        }
        public static int ChunksPerPacket { 
            get {
                return SettingsFile.ChunksPerPacket;
            } 
            set { SettingsFile.ChunksPerPacket = value; Save(); } 
        }
        public static int TargetPacketBytes {
            get {
                return SettingsFile.TargetPacketBytes;
            }
            set { SettingsFile.TargetPacketBytes = value; Save(); }
        }
        public static int MaxInFlightPackets {
            get {
                return SettingsFile.MaxInFlightPackets;
            }
            set { SettingsFile.MaxInFlightPackets = value; Save(); }
        }
        public static double PacketDelay { 
            get { return SettingsFile.PacketDelay; } 
            set { SettingsFile.PacketDelay = value; Save(); } 
        }
        public static bool VerboseDebug { 
            get { return SettingsFile.VerboseDebug; } 
            set { SettingsFile.VerboseDebug = value; Save(); } 
        }
        public static bool WaypointUpload { 
            get { return SettingsFile.WaypointUpload; } 
            set { SettingsFile.WaypointUpload = value; Save(); } 
        }
        public static bool WaypointDownload { 
            get { return SettingsFile.WaypointDownload; } 
            set { SettingsFile.WaypointDownload = value; Save(); } 
        }

        private static ICoreAPI Api;
        private static string SettingsPath;

        public static void Init(ICoreAPI api, string modId)
        {
            Api = api;
            SettingsPath = Path.Combine(api.GetOrCreateDataPath("ModConfig"), $"{modId}.json");
        }
        public static void Load()
        {
            SettingsFile settingsFile = null;
            SettingsFile = new();
            if (File.Exists(SettingsPath))
            {
                try
                {
                    string json = File.ReadAllText(SettingsPath);
                    settingsFile = JsonUtil.FromString<SettingsFile>(json);
                }
                catch (Exception ex)
                {
                    Api.Logger.Error($"{CartographyTableConstants.MAP_EVENT} Failed to load {SettingsPath}: {ex.Message}. Using defaults.");
                }
            }

            if (settingsFile != null)
            {
                SettingsFile = settingsFile;
                return;
            }

            SettingsFile.ImmersiveMode = false;
            SettingsFile.ChunksPerPacket = 25;
            SettingsFile.TargetPacketBytes = 524288;
            SettingsFile.MaxInFlightPackets = 3;
            SettingsFile.PacketDelay = 0.2;
            SettingsFile.VerboseDebug = false;
            SettingsFile.WaypointDownload = true;
            SettingsFile.WaypointUpload = true;
            Save();
        }

        public static void Save()
        {
            File.WriteAllText(SettingsPath, JsonUtil.ToString(SettingsFile));
        }
    }
}