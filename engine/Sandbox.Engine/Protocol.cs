namespace Sandbox.Engine;

/// <summary>
/// A centralized place to access the protocols
/// </summary>
public static class Protocol
{
	/// <summary>
	/// We cannot play packages with an Api version higher than this.
	/// </summary>
	public static int Api => 40;

	/// <summary>
	/// The protocol we host on and require from joining clients.
	/// </summary>
	public static int Network => 1135;

	internal const int LegacyNetwork = 1132;

	/// <summary>
	/// Hosts from this on take <see cref="Sandbox.Network.InternalMessageType.MulticastParts"/>, and limit what a client
	/// sends to other players.
	/// </summary>
	internal const int RelayLimits = 1135;

	internal static bool CanJoin( int protocol ) => protocol == Network || protocol is 1134 or LegacyNetwork;
}

// Api Versions
// 40. 14 December 2026 - UI and graphics assembly split: Panel.Scene/GameObject are extension properties, the obsolete Panel.Scene setter is removed; IPanelDraw uses PaintCommandList and PaintMipmapFilter
// 39. 10 December 2026 - Sandboxed .NET runtime: packages are recompiled against the real framework types, the Safe* wrappers are gone
// 38. 09 December 2026 - Security hardening: framework base class allow-list, extern members, safe OfType and compression streams
// 37. 04 December 2026 - Scene load rework
// 36. 03 December 2026 - SceneCameraDebugMode.ReactiveMask removed with the FSR3 reactive mask
// 35. 30 November 2026 - Security hardening: locked readers and codecs, packages are recompiled under the new access rules
// 34. 28 November 2026 - Security hardening: packages are recompiled under the tighter access rules
// 33. 29 October 2026 - AG2 adds the Sandbox.Animation namespace; AssetType.AnimationGraph now selects .ag, use LegacyAnimationGraph for .vanmgrph
// 32. 22 October 2026 - ModelPhysics bodies and joints use NetList
// 31. 17 October 2026 - Network stuff
// 30. 05 October 2026 - Compiled sounds support Opus and Vorbis compression
// 29. 29 August 2026 - Shipped packages run the engine's base, not their embedded copy
// 28. 08 July 2026 - Map lights become Light components, stops old servers from loading garbage data
// 27. 29 June 2026 - Failed attempt to switch xxhash3 to System.IO.Hashing
// 26. 15 June 2026 - Frontend mounts, manual mount opt-in
// 25. 27 March 2026 - Shadows 2
// 24. 21 January 2026 - Weekly update
// 21. 12 July 2025 - Monthly update
// 20. 01 July 2025 - Monthly update
// 19. 06 May 2025 - New prefabs
// 18. 10 Mar 2025 - First staging version 


// Network Versions
// 1135. 23 December 2026 - Clients and the host send each other several relayed messages in one, MulticastParts
// 1134. 16 December 2026 - Zstandard compression for large snapshots
// 1133. 16 December 2026 - Collision sounds send the surface name hash instead of the local index
// 1132. 14 December 2026 - Network file requests carry a source, revision, offset and manifest checksum
// 1131. 8 December 2026 - LoadSceneBeginMsg carries the load target; scene snapshots carry the scene's name; LoadSceneSnapshotMsg carries the host's map
// 1130. 8 December 2026 - Snapshots reference blobs from mounted files instead of sending them
// 1129. 6 December 2026 - Snapshots carry the age of fixed-step transforms
// 1128. 3 December 2026 - Peers tell the host when they see someone joining, the host takes the joiner's snapshot after and sends what to mount with it
// 1127. 4 December 2026 - Snapshots name objects and synced values by number once the receiver has them, with varint headers, and send transforms quantized and rigidbody velocities as half floats
// 1126. 29 November 2026 - Shot claims carry the hit bone and the host relays bullet damage and impulses to prop owners
// 1125. 24 November 2026 - User commands pack named actions, controller axes, aim angles, mouse movement and wheel deltas
// 1121. 23 November 2026 - ServerInfo says whether the host is a dedicated server
// 1120. 22 November 2026 - Object create and refresh messages carry their JSON as UTF-8 bytes
// 1119. 18 November 2026 - CodeArchive join snapshots advertise checksums
// 1118. 16 November 2026 - WorkshopItems table for maps and addons; game Workshop ID in ServerInfo
// 1117. 11 November 2026 - Scripts string table and ServerPackages resource readiness payload
// 1116. 4 November 2026 - LoadSceneSnapshotMsg carries the maps to mount
// 1115. 29th October 2026 - Voice travels as VoiceChatBroadcastMsg instead of the Msg_Voice RPC
// 1114. 29 October 2026 - ParticleFloat uses an explicit BytePack format
// 1113. 26th October 2026 - ServerInfo says which version of the game's workshop item the host has
// 1112. 25th October 2026 - ServerInfo carries the host's SteamId
// 1109. 14th October 2026 - Network rebuild: delta snapshot clusters, 32 bit snapshot ids, multicast relays, raw typed RPCs, targeted messages removed
// 1108. 12th October 2026 - Delta snapshots carry the sender's time
// 1107. 11th October 2026 - Server packages say which version of their workshop item the server has
// 1106. 08th October 2026 - Hosts enforce private lobbies: AllowJoinMsg, privacy in the host handoff
// 1105. 27th September 2026 - Voice is captured with SDL and encoded with Opus instead of Steam voice
// 1104. 04th September 2026 - Host migration handoff messages, HostMigration in ServerInfo
// 1103. 29th June 2026 - Failed attempt to switch xxhash3 to System.IO.Hashing
// 1102. 14th May 2026 - Connection display names are resolved locally
// 1101. 04th May 2026 - TargetedInternalMessage uses ISerializer (wire format change)
// 1100. 30th March 2026 - Compress-before-chunk, chunking moved to wire layer
// 1099. 24th Feburary 2026 - ResourceId is now a long
// 1098. 20th Feburary 2026 - Send network time as double
// 1097. 13rd January 2026 - Support for binary blobs
// 1096. 05th December 2025 - NetworkFlags + Transform Sync Flags
// 1095. 23rd November 2025 - Snapshot parent salt
// 1094. 10th November 2025 - Network visibility
// 1093. 13th October 2025 - LZ4 compression
// 1092. 1st October 2025 - Networking optimizations
// 1091. 5th Sept 2025 - FastHash changes
// 1090. 12th August - Delta snapshot changes
// 1087. 14 May 2025 - GameObject (reference) ByteReader/Writer improvements
// 1086. 8 May 2025 - Server time changed to double
// 1085. 10 Mar 2025 - First staging version 
