using Sandbox.Engine;
using System.Text.Json.Nodes;
using System.Threading;

namespace Sandbox;

/// <summary>
/// Loads clothing published to the Steam Workshop. An item stays installed once it's been loaded.
/// </summary>
internal static class WorkshopClothing
{
	static readonly Dictionary<ulong, Task<WorkshopFileSystem>> installs = new();

	/// <summary>
	/// Downloads a clothing item's Workshop files, mounts them in <paramref name="context"/> and loads its clothing.
	/// Null if it couldn't.
	/// </summary>
	internal static async Task<Clothing> LoadAsync( ulong id, GlobalContext context, CancellationToken token )
	{
		if ( id == 0 ) return null;

		var files = await Install( id ).WaitAsync( token );
		if ( files is null ) return null;

		var asset = FindPrimaryAsset( files );
		if ( asset is null )
		{
			Log.Warning( $"Workshop clothing {id} has no clothing in it" );
			return null;
		}

		if ( context.ResourceSystem.Get<Clothing>( asset ) is { } loaded )
			return loaded;

		context.FileMount.Mount( files );
		return context.ResourceSystem.LoadGameResource<Clothing>( asset, files );
	}

	/// <summary>
	/// The item's download, shared by everything wearing it. One that failed is tried again.
	/// </summary>
	static Task<WorkshopFileSystem> Install( ulong id )
	{
		lock ( installs )
		{
			if ( installs.TryGetValue( id, out var install ) && !(install.IsCompletedSuccessfully && install.Result is null) )
				return install;

			install = OpenAsync( id );
			installs[id] = install;
			return install;
		}
	}

	static async Task<WorkshopFileSystem> OpenAsync( ulong id )
	{
		try
		{
			return await WorkshopItems.OpenAsync( id, default );
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Couldn't install Workshop clothing {id} ({e.Message})" );
			return null;
		}
	}

	/// <summary>
	/// The clothing the item's metadata names, or failing that the only one it has
	/// </summary>
	static string FindPrimaryAsset( WorkshopFileSystem files )
	{
		var asset = Json.Deserialize<JsonObject>( files.Metadata?.Meta ?? "{}" )?["PrimaryAsset"]?.GetValue<string>();
		if ( !string.IsNullOrWhiteSpace( asset ) && files.FileExists( $"{asset}_c" ) )
			return asset;

		return files.FindFile( "/", "*.clothing_c", true ).Select( x => x[..^2] ).OrderBy( x => x.Length ).FirstOrDefault();
	}
}
