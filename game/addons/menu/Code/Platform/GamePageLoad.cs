using Sandbox;

namespace MenuProject.Platform;

/// <summary>
/// Loads the Workshop details for a menu page, or the project on disk for a local game or map.
/// </summary>
public sealed class GamePageLoad( string ident, Package start = null, bool map = false )
{
	/// <summary>
	/// The Workshop ID or package ident from the menu link.
	/// </summary>
	public string Ident => ident;

	/// <summary>
	/// The local project opened by this link, if any.
	/// </summary>
	public Package Local { get; private set; }

	/// <summary>
	/// The published item displayed on this page.
	/// </summary>
	public Storage.QueryItem WorkshopItem { get; private set; }

	/// <summary>
	/// Whether the menu is still looking up the item.
	/// </summary>
	public bool Loading { get; private set; } = true;

	/// <summary>
	/// Resolves maps by Workshop ID or package ident, including a local map project. Games also support package links.
	/// </summary>
	public async Task Run()
	{
		try
		{
			var link = map ? await MenuUtility.ResolveMapAsync( ident ) : ident;
			if ( map ) Local = MenuUtility.FindMapProject( link );

			var query = GetWorkshopQuery( link );
			if ( query is null ) return;

			var page = await query.Run();
			if ( page.TotalCount != 1 || page.Items.FirstOrDefault() is not { } item ) return;
			if ( map && !item.Tags.Contains( "map", StringComparer.OrdinalIgnoreCase ) ) return;

			WorkshopItem = item;
		}
		catch ( Exception e )
		{
			Log.Warning( $"Couldn't load Workshop details for {ident}: {e.Message}" );
		}
		finally
		{
			Loading = false;
		}
	}

	Storage.Query GetWorkshopQuery( string link )
	{
		if ( ulong.TryParse( link, out var id ) )
			return new Storage.Query { FileIds = [id] };

		if ( map ) return null;

		var package = start;
		if ( package is null ) Package.TryGetCached( ident, out package );
		if ( package?.TypeName == "map" ) return null;

		if ( package is { IsRemote: false } )
		{
			Local = package;
			return package.WorkshopId == 0 ? null : new Storage.Query { FileIds = [package.WorkshopId] };
		}

		// Old menu links identify the item by the package key its publisher put on Steam.
		if ( !Package.TryParseIdentParts( ident, out var parts ) ) return null;

		return new Storage.Query
		{
			TagsExcluded = { "map" },
			KeyValues = { ["package"] = Package.FormatIdent( parts.org, parts.package ) }
		};
	}
}
