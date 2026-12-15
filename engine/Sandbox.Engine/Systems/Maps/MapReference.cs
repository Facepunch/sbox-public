using System.IO;
using System.Threading;
using Sandbox.Mounting;

namespace Sandbox;

/// <summary>
/// A map selected by a game, scene component or menu. A registered map project supplies its Workshop item's files.
/// </summary>
internal sealed class MapReference
{
	internal string Text { get; private set; }
	internal ulong WorkshopId { get; private set; }
	internal Package LocalProject { get; }
	internal string ShortName { get; private set; }
	internal string ServerTag => Text?.Contains( ':' ) == false ? Text : string.Empty;

	/// <summary>
	/// What to load it by - a Workshop item as <c>workshop://{id}</c>, anything else as <see cref="Text"/>.
	/// </summary>
	internal string Target => WorkshopId != 0 ? Storage.GetWorkshopUri( WorkshopId ) : Text;

	internal string Asset { get; private set; }
	internal string Title { get; private set; }

	readonly string mountIdent;
	readonly string lookupIdent;
	Action release;

	internal MapReference( SceneFile scene ) : this( scene.Package is { TypeName: "map" } p ? p.FullIdent : scene.ResourcePath )
	{
	}

	internal MapReference( string text )
	{
		// A Workshop item's known by its ID, as saves and handshakes have it
		if ( Storage.TryParseWorkshopUri( text, out var workshopId ) )
			text = workshopId.ToString();

		Text = text;

		if ( ulong.TryParse( text, out var id ) )
		{
			WorkshopId = id;
			if ( id != 0 ) LocalProject = Project.All.FirstOrDefault( x => IsMap( x ) && x.Package.WorkshopId == id )?.Package;
		}
		else if ( MountUtility.IsMountPath( text ) )
		{
			if ( MountUtility.TryParse( text, out mountIdent ) ) ShortName = Path.GetFileNameWithoutExtension( text );
		}
		else if ( IsAssetPath( text ) )
		{
			Asset = text;
			ShortName = Path.GetFileNameWithoutExtension( text );
		}
		else if ( Package.TryParseIdentParts( text, out var ident ) )
		{
			ShortName = ident.package;
			var project = Project.FindByIdent( ident.org, ident.package );
			if ( project is null ) lookupIdent = Package.FormatIdent( ident.org, ident.package );
			if ( IsMap( project ) ) LocalProject = project.Package;
		}
	}

	static bool IsMap( Project project ) => project is { Broken: false, Config.Type: "map" };

	/// <summary>
	/// Resolve an identifier to the Workshop ID used in saves and handshakes. Local projects take precedence.
	/// </summary>
	internal static async Task<MapReference> ResolveAsync( string text, Func<string, Task<ulong>> lookup = null )
	{
		var map = new MapReference( text );
		if ( map.lookupIdent is { } ident )
		{
			var id = await (lookup ?? Storage.LookupAsync)( ident );
			if ( id != 0 ) return new MapReference( id.ToString() );
		}
		else if ( map.WorkshopId == 0 && map.LocalProject is { WorkshopId: > 0 } project )
		{
			map.WorkshopId = project.WorkshopId;
			map.Text = map.WorkshopId.ToString();
			map.ShortName = null;
		}

		return map;
	}

	internal void Release()
	{
		release?.Invoke();
		release = null;
	}

	/// <summary>
	/// Open the map and keep its requirement until <see cref="Release"/> - for a scene that's loading the map's scene
	/// or vpk itself. Null if it can't be opened.
	/// </summary>
	internal async Task<string> OpenAndKeepAsync( CancellationToken token )
	{
		Release();

		var opened = await OpenAsync( token );
		if ( opened.Asset is null ) return null;

		release = opened.Release;
		if ( mountIdent is null ) Asset = opened.Asset;
		return opened.Asset;
	}

	/// <summary>
	/// Get the asset a component loads and the requirement it releases on unload.
	/// </summary>
	internal async Task<(string Asset, Action Release)> OpenAsync( CancellationToken token )
	{
		if ( LocalProject is { } project )
		{
			var asset = project.PrimaryAsset ?? Text;
			Title = project.Title;

			var owner = Networking.IsHost ? ServerPackages.Current : null;
			var ident = project.GetVersionedIdent();
			if ( await ServerPackages.DownloadAndMount( ident, token ) is null ) return default;

			return (asset, owner is null ? null : () => owner.RemoveRequirement( ident ));
		}

		if ( WorkshopId != 0 )
		{
			var items = WorkshopItems.Current;
			var opened = await items.OpenMapAsync( WorkshopId, token );
			Title = items.Get( WorkshopId )?.Metadata?.Title;
			return opened;
		}

		if ( mountIdent is not null )
		{
			var mount = await Mounting.Directory.Mount( mountIdent );
			if ( mount?.GetByPath( Text ) is { Type: Mounting.ResourceType.Scene } scene )
			{
				Title = (scene as ITitleProvider)?.Title ?? scene.Name;
				return (scene.Path, null);
			}
		}

		if ( Asset is not null ) return (Asset, null);
		Log.Warning( $"Can't load map '{Text}' - use a Workshop item ID, a map identifier, a map asset path or a mounted scene." );
		return default;
	}

	/// <summary>
	/// Just resolve info. Clients do this instead of the full open
	/// </summary>
	internal async Task ResolveInfoAsync()
	{
		Title ??= (await GetInfoAsync()).Title;
	}

	/// <summary>
	/// Title the loading screen with this target's map, once it's looked up - or "Loading Scene" without one, such as a
	/// path, which has only got its file name. Leaves it be once <paramref name="isCurrent"/> says that load's gone.
	/// </summary>
	internal static async Task ShowLoadingTitleAsync( string target, Func<bool> isCurrent )
	{
		LoadingScreen.Title = null;

		string title = null;
		if ( target is not null && new MapReference( target ) is { Asset: null } map )
		{
			try { await map.ResolveInfoAsync(); }
			catch ( Exception e ) { Log.Warning( e, $"Couldn't look up {target}'s title" ); }

			title = map.Title;
		}

		if ( !isCurrent() || !LoadingScreen.IsVisible ) return;

		// unless loading's said what it's doing meanwhile
		if ( title is not null ) LoadingScreen.Title = $"Loading {title}";
		else LoadingScreen.Title ??= "Loading Scene";
	}

	/// <summary>
	/// Get the display name and art without mounting or downloading the map.
	/// </summary>
	internal async Task<(string Title, string Thumb, Texture Thumbnail)> GetInfoAsync()
	{
		if ( LocalProject is { } project ) return (project.Title, project.ThumbWide, null);
		if ( WorkshopId != 0 )
		{
			var item = await Storage.GetItemAsync( WorkshopId );
			return (item?.Title, item?.Thumbnail, null);
		}

		if ( mountIdent is not null )
		{
			await Mounting.Directory.WaitForSourcesAsync();
			var meta = Mounting.Directory.GetMetadata( Text );
			return (meta?.Title ?? meta?.Name, null, meta?.Thumbnail);
		}

		return (Asset is null ? null : ShortName, null, null);
	}

	internal static bool IsAssetPath( string path ) => AssetDownloadCache.IsLegalDownload( path )
		&& !Path.IsPathRooted( path )
		&& Path.GetExtension( path ).ToLowerInvariant() is ".scene" or ".vmap" or ".vpk";

	internal static bool Contains( BaseFileSystem files, string path )
	{
		if ( path.EndsWith( ".scene", StringComparison.OrdinalIgnoreCase ) )
			return files.FileExists( path + "_c" ) || files.FileExists( path );

		return files.FileExists( Path.ChangeExtension( path, ".vpk" ) );
	}
}
