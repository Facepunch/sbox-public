using System.Threading;
using System.Text.Json;
using Sandbox.Network;

namespace Sandbox;

/// <summary>
/// Selects Workshop addons for a game and remembers which ones are enabled.
/// </summary>
internal static class WorkshopAddons
{
	static CookieContainer addonSettings;
	static CookieContainer AddonSettings => addonSettings ??= new( "workshop-addons", true );

	/// <summary>
	/// Host-published compatibility list. Sent to clients before required Workshop items are validated so
	/// developer-session clients without the game's package can still accept inherited addons.
	/// </summary>
	internal static readonly StringTable CompatibleTargetsTable = new( "CompatibleAddonTargets", false );

	/// <summary>
	/// The list published by the host. Null if no host has announced one (clients fall back to their own
	/// package; a server with no compatible targets sends an empty list to ensure consistent behaviour).
	/// </summary>
	internal static string[] GetNetworkCompatibleTargets()
	{
		if ( !CompatibleTargetsTable.Entries.TryGetValue( "targets", out var entry ) ) return null;
		return entry.ReadJson<string[]>();
	}

	/// <summary>
	/// Subscribed addons targeting this game that the user has left enabled.
	/// </summary>
	internal static async Task<Storage.QueryItem[]> GetEnabledAddonsAsync( string gameIdent, CancellationToken token = default )
	{
		// Filter tags after the query so IDs from failed pages keep their subscription order.
		var result = await new Storage.Query { SubscribedOnly = true }.Run( token );

		// Dedicated server subscriptions are already an explicit choice by the operator.
		var addons = await SelectAddonsAsync( result, gameIdent,
			( id, own ) => Storage.IsSubscribed( id ) && (Application.IsDedicatedServer || IsAddonEnabled( gameIdent, id, own )),
			Storage.ReadInstallBatchAsync, token, Application.GamePackage?.Info.CompatibleAddonTargets );
		await Storage.PrefetchInstallDetailsAsync( addons, token );
		return addons;
	}

	internal static async Task<Storage.QueryItem[]> SelectAddonsAsync( Storage.QueryResult result, string gameIdent,
		Func<ulong, bool, bool> enabled, Func<ulong[], CancellationToken, Task<Storage.InstallInfo[]>> readBatch, CancellationToken token,
		string[] compatibleTargets = null )
	{
		Dictionary<ulong, Storage.QueryItem> recovered = null;
		if ( result.Failed )
		{
			Log.Warning( "Steam couldn't return all Workshop subscriptions. Checking installed addon metadata for missing details." );
			// Only skip explicitly disabled items until the installed metadata tells us which default applies.
			var missing = result.Items.Where( item => !item.Banned && string.IsNullOrEmpty( item.Title )
				&& result.FailedIds?.Contains( item.Id ) == true && enabled( item.Id, true ) ).Select( item => item.Id );
			recovered = new();
			// Limit time under the Steam shutdown lock. File reads run outside it, off the game thread.
			foreach ( var ids in missing.Chunk( 32 ) )
			{
				var installs = await readBatch( ids, token );
				if ( installs is null ) break;
				var local = await Task.Run( () => ReadInstalledAddons( installs, gameIdent, compatibleTargets, token ), token );
				foreach ( var addon in local ) recovered[addon.Id] = addon;
			}
		}

		var addons = new List<Storage.QueryItem>();
		foreach ( var item in result.Items )
		{
			token.ThrowIfCancellationRequested();
			if ( item.Banned ) continue;
			if ( recovered is not null && recovered.TryGetValue( item.Id, out var addon ) )
			{
				if ( enabled( item.Id, TargetsGame( addon, gameIdent ) ) ) addons.Add( addon );
				continue;
			}

			var own = TargetsGame( item, gameIdent );
			if ( !own && compatibleTargets?.Any( target => TargetsGame( item, target ) ) != true ) continue;
			if ( !item.Tags.Contains( "addon", StringComparer.OrdinalIgnoreCase ) || !enabled( item.Id, own ) ) continue;

			// Validate the item itself; addons have no backend package to look up.
			if ( !IsAddonForGame( item, gameIdent, compatibleTargets, requireTargetTag: true ) )
			{
				Log.Warning( $"Skipping Workshop item {item.Id}: its metadata does not describe an addon for '{gameIdent}'." );
				continue;
			}

			addons.Add( item );
		}

		return addons.ToArray();
	}

	internal static bool TargetsGame( Storage.QueryItem item, string gameIdent )
		=> item.Tags.Contains( $"target_ident:{gameIdent}", StringComparer.OrdinalIgnoreCase );

	static List<Storage.QueryItem> ReadInstalledAddons( Storage.InstallInfo[] installs, string gameIdent, string[] compatibleTargets, CancellationToken token )
	{
		var addons = new List<Storage.QueryItem>();
		foreach ( var item in installs )
		{
			token.ThrowIfCancellationRequested();
			var folder = Storage.AddonDownloads.LocalFolder( item );
			if ( folder is null || WorkshopItemMetaData.Read( folder ) is not { } local ) continue;
			if ( local.WorkshopId != 0 && local.WorkshopId != item.PublishedFileId ) continue;
			if ( GetAddonTarget( local, gameIdent, compatibleTargets ) is not { } target ) continue;
			addons.Add( new Storage.QueryItem
			{
				Id = item.PublishedFileId,
				Title = local.Title ?? $"Workshop item {item.PublishedFileId}",
				InstalledAddonFolder = folder,
				Tags = [$"target_ident:{target}"]
			} );
		}
		return addons;
	}

	/// <summary>
	/// Verifies the Workshop item's own metadata, without resolving a backend package.
	/// </summary>
	internal static bool IsAddonForGame( Storage.QueryItem item, string gameIdent, string[] compatibleTargets = null, bool requireTargetTag = false )
	{
		if ( item is null || item.Id == 0 || item.Banned || !item.Tags.Contains( "addon", StringComparer.OrdinalIgnoreCase ) ) return false;

		try
		{
			var metadata = JsonSerializer.Deserialize<WorkshopItemMetaData>( item.Metadata ?? "" );
			if ( GetAddonTarget( metadata, gameIdent, compatibleTargets ) is not { } target ) return false;
			return !requireTargetTag || MatchesTargetTag( item, gameIdent, target );
		}
		catch ( JsonException )
		{
			return false;
		}
	}

	/// <summary>
	/// Checks that the game accepts the target. At startup the installed target must also match the subscription.
	/// </summary>
	internal static bool IsAddonMetadataForGame( WorkshopItemMetaData? metadata, string gameIdent, string[] compatibleTargets = null, Storage.QueryItem subscription = null )
	{
		if ( GetAddonTarget( metadata, gameIdent, compatibleTargets ) is not { } target ) return false;
		return subscription is null || target == gameIdent || MatchesTargetTag( subscription, gameIdent, target );
	}

	static bool MatchesTargetTag( Storage.QueryItem item, string gameIdent, string target )
	{
		// An extra tag for this game mustn't turn an inherited addon on by default.
		if ( TargetsGame( item, gameIdent ) ) return target == gameIdent;
		return TargetsGame( item, target );
	}

	static string GetAddonTarget( WorkshopItemMetaData? metadata, string gameIdent, string[] compatibleTargets )
	{
		if ( metadata is not { } value || !string.Equals( value.TypeName, "addon", StringComparison.OrdinalIgnoreCase ) ) return null;

		string parent;
		try
		{
			using var meta = JsonDocument.Parse( value.Meta ?? "{}" );
			if ( meta.RootElement.ValueKind != JsonValueKind.Object
				|| !meta.RootElement.TryGetProperty( "ParentPackage", out var targetProperty )
				|| targetProperty.ValueKind != JsonValueKind.String ) return null;
			parent = targetProperty.GetString();
		}
		catch ( JsonException )
		{
			return null;
		}

		if ( !Package.TryParseIdentParts( parent, out var target ) || !Package.TryParseIdentParts( gameIdent, out var game ) ) return null;
		if ( string.Equals( target.org, game.org, StringComparison.OrdinalIgnoreCase )
			&& string.Equals( target.package, game.package, StringComparison.OrdinalIgnoreCase ) ) return gameIdent;

		var ident = $"{target.org}.{target.package}";
		return !ident.Contains( '*' ) && compatibleTargets?.Contains( ident, StringComparer.OrdinalIgnoreCase ) == true ? ident : null;
	}

	/// <summary>
	/// Whether a subscribed addon should load when hosting this game. Only the game's own addons default on.
	/// </summary>
	internal static bool IsAddonEnabled( string gameIdent, ulong id, bool defaultEnabled = true )
		=> AddonSettings.Get( $"{gameIdent.ToLowerInvariant()}.{id}", defaultEnabled );

	/// <summary>
	/// Remember an addon's enabled state for the next launch without changing its subscription.
	/// </summary>
	internal static void SetAddonEnabled( string gameIdent, ulong id, bool enabled )
	{
		AddonSettings.Set( $"{gameIdent.ToLowerInvariant()}.{id}", enabled );
		AddonSettings.Save();
	}

	/// <summary>
	/// Set the enabled state of many addons and save once.
	/// </summary>
	internal static void SetAddonsEnabled( string gameIdent, IEnumerable<ulong> ids, bool enabled )
	{
		var game = gameIdent.ToLowerInvariant();
		foreach ( var id in ids )
		{
			AddonSettings.Set( $"{game}.{id}", enabled );
		}

		AddonSettings.Save();
	}
}
