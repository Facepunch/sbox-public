using System;

namespace Sandbox;

public static partial class MenuUtility
{
	/// <summary>
	/// The part of the screen that's the game's (<see cref="Screen.SafeArea"/>) - what the platform menu leaves clear,
	/// its dock over a game's own menu. Null gives it the whole screen again.
	/// </summary>
	public static void SetSafeArea( Rect? area ) => Screen.SafeAreaOverride = area;

	/// <summary>
	/// Add a game project from disk (its .sbproj) and compile it here, against this engine - so a game can be tried in
	/// the menu without publishing it. Its local package, or null if it didn't load.
	/// </summary>
	public static async Task<Package> AddLocalGame( string sbprojPath )
	{
		var project = await Project.AddGameFromFile( sbprojPath );
		if ( project is null )
		{
			Log.Warning( $"Couldn't load the game project {sbprojPath}" );
			return null;
		}

		return project.Package;
	}

	/// <summary>
	/// Games available in the menu selector from the shared project list.
	/// </summary>
	public static Package[] FindInstalledGames() => FindInstalledProjects( "game" );

	/// <summary>
	/// Project artwork for a local game's default menu.
	/// </summary>
	public static IReadOnlyList<string> GetMenuBackgrounds( Package package ) => (package as LocalPackage)?.MenuBackgrounds ?? [];

	/// <summary>
	/// Map packages available to the chooser from registered local projects.
	/// </summary>
	public static Package[] FindInstalledMaps() => FindInstalledProjects( "map" );

	static Package[] FindInstalledProjects( string type ) => Project.All
		.Where( x => x.Config.Type == type && !x.Broken && (type != "game" || !x.Config.GetMetaOrDefault( "HideFromGameSelector", false )) )
		.OrderBy( x => x.Config.Title, StringComparer.OrdinalIgnoreCase )
		.Select( x => x.Package ).ToArray();

	/// <summary>
	/// The game the platform menu opens on before anything's been picked - the installed Sandbox addon.
	/// </summary>
	public static Package GetDefaultGame() => Project.FindByIdent( DefaultGameIdent ) is { Broken: false, Config.Type: "game" } project ? project.Package : null;

	/// <summary>
	/// The package the platform menu opens at startup.
	/// </summary>
	public const string DefaultGameIdent = "facepunch.sandbox";

	/// <summary>
	/// The game published as this Workshop item, to play. Null if there isn't one.
	/// </summary>
	public static async Task<Package> FetchWorkshopGameAsync( ulong id )
	{
		if ( id == 0 ) return null;

		// Ask Steam for game details at most a minute old.
		var item = await Sandbox.Storage.GetItemAsync( id, maxCacheAge: 60 );
		if ( item?.PackageIdent is not { } ident ) return null;

		return await Package.FetchAsync( ident, false );
	}

	/// <summary>
	/// What the map chooser picks for a Workshop map: <c>workshop://{id}</c>. Null for a missing item.
	/// </summary>
	public static string LaunchMapOf( Sandbox.Storage.QueryItem map ) => map is { Id: > 0 } ? MapTarget( map.Id ) : null;

	/// <summary>
	/// A Workshop map as the map chooser has it: <c>workshop://{id}</c>.
	/// </summary>
	public static string MapTarget( ulong workshopId ) => Sandbox.Storage.GetWorkshopUri( workshopId );

	/// <summary>
	/// Swaps a map's package ident for the Workshop item ID it's published as. Anything else comes back as it is.
	/// </summary>
	public static async Task<string> ResolveMapAsync( string map ) => (await MapReference.ResolveAsync( map )).Text;

	/// <summary>
	/// A map's name and picture, from its local project, its Workshop item or the mounted game it's in. The picture is
	/// a URL or a texture. Looking up these details does not install the map.
	/// </summary>
	public static async Task<(string Title, string Thumb, Texture Thumbnail)> FetchMapDetailsAsync( string map )
	{
		// Server listings only need display metadata. Never use an unverified match to install content.
		var reference = await MapReference.ResolveAsync( map, async ident => (await FindServerItem( ident, "map" )).Item?.Id ?? 0 );
		return await reference.GetInfoAsync();
	}

	/// <summary>
	/// Display details for a game advertised by a Steam server.
	/// </summary>
	public static Task<(Sandbox.Storage.QueryItem Item, bool Failed)> FindServerGameAsync( string ident ) => FindServerItem( ident, "game" );

	static async Task<(Sandbox.Storage.QueryItem Item, bool Failed)> FindServerItem( string ident, string tag )
	{
		if ( !Package.TryParseIdentParts( ident, out var parts ) ) return default;
		var key = Package.FormatIdent( parts.org, parts.package );
		var result = await new Sandbox.Storage.Query { TagsRequired = { tag }, KeyValues = { { "package", key } } }.Run();
		return (result.Items.FirstOrDefault( x => x.PackageIdent == key ), result.Failed);
	}

	/// <summary>
	/// Resolve a menu selection and get its display details without installing it.
	/// </summary>
	public static async Task<(string Map, string Title, string Thumb, Texture Thumbnail)> LookupMapAsync( string map )
	{
		var reference = await MapReference.ResolveAsync( map );
		var info = await reference.GetInfoAsync();
		return (reference.Target, info.Title, info.Thumb, info.Thumbnail);
	}

	/// <summary>
	/// The registered map project a map loads from, or null. It's found by the Workshop item it's published as, or by its identifier.
	/// </summary>
	public static Package FindMapProject( string map ) => new MapReference( map ).LocalProject;

	/// <summary>
	/// The Workshop item a map string names, or 0 if it isn't one.
	/// </summary>
	public static ulong GetMapWorkshopId( string map ) => ulong.TryParse( map, out var id ) ? id : 0;

	/// <summary>
	/// The tags a game can be found by - what it is, as its publisher picked
	/// </summary>
	public static IReadOnlyList<string> WorkshopGameTags => Sandbox.Storage.GameTags;

	/// <summary>
	/// The tags a game can be found by - how it's played, from its player settings
	/// </summary>
	public static IReadOnlyList<string> WorkshopPlayerTags { get; } = ["Singleplayer", "Multiplayer", "Co-op", "Versus"];

	/// <summary>
	/// The games sbox.game features, in its order, as the Workshop has them
	/// </summary>
	[Obsolete( "The Featured menu page has been retired. Use Storage.Query to browse games." )]
	public static async Task<Sandbox.Storage.QueryItem[]> FindFeaturedWorkshopGamesAsync( int count = 24 )
	{
		var featured = await Package.FindAsync( "type:game in:facepunch.featured-games", count );
		var ids = await Task.WhenAll( (featured?.Packages ?? []).Select( GetWorkshopIdAsync ) );

		return await FetchWorkshopItemsInOrderAsync( ids.Where( x => x != 0 ).Distinct().ToArray() );
	}

	/// <summary>
	/// Your Workshop games - the ones in <paramref name="recent"/> first, in that order, then everything else installed
	/// here.
	/// </summary>
	public static async Task<Sandbox.Storage.QueryItem[]> FindYourWorkshopGamesAsync( IReadOnlyCollection<ulong> recent )
	{
		var played = await FetchWorkshopItemsInOrderAsync( recent );
		var installed = await new Sandbox.Storage.Query { InstalledOnly = true, TagsRequired = { "game" } }.Run();

		return played.Concat( installed.Items ).DistinctBy( item => item.Id ).ToArray();
	}

	/// <summary>
	/// These items from the Workshop, in this order - leaving out any it hasn't got
	/// </summary>
	static async Task<Sandbox.Storage.QueryItem[]> FetchWorkshopItemsInOrderAsync( IReadOnlyCollection<ulong> ids )
	{
		if ( ids.Count == 0 ) return [];

		var result = await Sandbox.Storage.QueryFilesAsync( ids, default );
		var found = result.Items.ToDictionary( x => x.Id );
		return ids.Select( found.GetValueOrDefault ).Where( x => x is not null ).ToArray();
	}

}
