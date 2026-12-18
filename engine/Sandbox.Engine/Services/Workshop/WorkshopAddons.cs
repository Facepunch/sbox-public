using System.Threading;
using System.Text.Json;

namespace Sandbox;

/// <summary>
/// Selects Workshop addons for a game and remembers which ones are enabled.
/// </summary>
internal static class WorkshopAddons
{
	static CookieContainer addonSettings;
	static CookieContainer AddonSettings => addonSettings ??= new( "workshop-addons", true );

	/// <summary>
	/// Subscribed addons targeting this game that the user has left enabled.
	/// </summary>
	internal static async Task<Storage.QueryItem[]> GetEnabledAddonsAsync( string gameIdent, CancellationToken token = default )
	{
		// Filter tags after the query so IDs from failed pages keep their subscription order.
		var result = await new Storage.Query { SubscribedOnly = true }.Run( token );
		var addons = await SelectAddonsAsync( result, gameIdent, id => Storage.IsSubscribed( id ) && IsAddonEnabled( gameIdent, id ),
			Storage.ReadInstallInfoAsync, token );
		await Storage.PrefetchInstallDetailsAsync( addons, token );
		return addons;
	}

	internal static async Task<Storage.QueryItem[]> SelectAddonsAsync( Storage.QueryResult result, string gameIdent,
		Func<ulong, bool> enabled, Func<ulong, CancellationToken, Task<Storage.InstallInfo>> readInstall, CancellationToken token )
	{
		if ( result.Failed )
			Log.Warning( "Steam couldn't return all Workshop subscriptions. Checking installed addon metadata for missing details." );

		var target = $"target_ident:{gameIdent}";
		var addons = new List<Storage.QueryItem>();
		foreach ( var item in result.Items )
		{
			token.ThrowIfCancellationRequested();
			if ( item.Banned ) continue;
			if ( result.FailedIds?.Contains( item.Id ) == true && string.IsNullOrEmpty( item.Title ) )
			{
				if ( !enabled( item.Id ) ) continue;
				var folder = Storage.AddonDownloads.LocalFolder( await readInstall( item.Id, token ) );
				if ( folder is null ) continue;

				var metadata = await Task.Run( () => WorkshopItemMetaData.Read( folder ), token );
				if ( metadata is not { } local || !IsAddonMetadataForGame( local, gameIdent ) ) continue;
				if ( local.WorkshopId != 0 && local.WorkshopId != item.Id ) continue;
				addons.Add( new Storage.QueryItem { Id = item.Id, Title = local.Title ?? $"Workshop item {item.Id}", InstalledAddonFolder = folder } );
				continue;
			}

			if ( !item.Tags.Contains( target, StringComparer.OrdinalIgnoreCase ) ||
				!item.Tags.Contains( "addon", StringComparer.OrdinalIgnoreCase ) || !enabled( item.Id ) ) continue;

			// Validate the item itself; addons have no backend package to look up.
			if ( !IsAddonForGame( item, gameIdent ) )
			{
				Log.Warning( $"Skipping Workshop item {item.Id}: its metadata does not describe an addon for '{gameIdent}'." );
				continue;
			}

			addons.Add( item );
		}

		return addons.ToArray();
	}

	/// <summary>
	/// Verifies the Workshop item's own metadata, without resolving a backend package.
	/// </summary>
	internal static bool IsAddonForGame( Storage.QueryItem item, string gameIdent )
	{
		if ( item is null || item.Id == 0 || item.Banned || !item.Tags.Contains( "addon", StringComparer.OrdinalIgnoreCase ) ) return false;

		try
		{
			return IsAddonMetadataForGame( JsonSerializer.Deserialize<WorkshopItemMetaData>( item.Metadata ?? "" ), gameIdent );
		}
		catch ( JsonException )
		{
			return false;
		}
	}

	/// <summary>
	/// Checks that addon metadata targets the current game.
	/// </summary>
	internal static bool IsAddonMetadataForGame( WorkshopItemMetaData? metadata, string gameIdent )
	{
		if ( metadata is not { } value || !string.Equals( value.TypeName, "addon", StringComparison.OrdinalIgnoreCase ) ) return false;

		string parent;
		try
		{
			using var meta = JsonDocument.Parse( value.Meta ?? "{}" );
			if ( meta.RootElement.ValueKind != JsonValueKind.Object
				|| !meta.RootElement.TryGetProperty( "ParentPackage", out var targetProperty )
				|| targetProperty.ValueKind != JsonValueKind.String ) return false;
			parent = targetProperty.GetString();
		}
		catch ( JsonException )
		{
			return false;
		}

		return Package.TryParseIdentParts( parent, out var target )
			&& Package.TryParseIdentParts( gameIdent, out var game )
			&& string.Equals( target.org, game.org, StringComparison.OrdinalIgnoreCase )
			&& string.Equals( target.package, game.package, StringComparison.OrdinalIgnoreCase );
	}

	/// <summary>
	/// Whether a subscribed addon should load when hosting this game. Enabled by default.
	/// </summary>
	internal static bool IsAddonEnabled( string gameIdent, ulong id )
		=> AddonSettings.Get( $"{gameIdent.ToLowerInvariant()}.{id}", true );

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
