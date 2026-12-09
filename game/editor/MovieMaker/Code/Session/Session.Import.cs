using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Sandbox.MovieMaker;

namespace Editor.MovieMaker;

#nullable enable

partial class Session
{
	/// <summary>
	/// Captures being imported, and the name of the sequence track showing each one's placeholder.
	/// </summary>
	private readonly Dictionary<PendingSequenceBlock, string> _pendingImports = new();

	private void ImportMovieFromCapture( string fullPath, MovieTime time = default )
	{
		var dstPath = Path.Combine( "movies", "captures", Path.GetFileName( fullPath ) );

		if ( ResourceLibrary.TryGet( dstPath, out MovieResource existing ) )
		{
			ImportMovie( existing, time );
			return;
		}

		_ = ImportMovieFromCaptureAsync( fullPath, dstPath, time );
	}

	/// <summary>
	/// Shows a placeholder sequence block while installing the cloud assets a capture needs, like the prefabs and map
	/// of the game it was recorded in, then copies it into the project and adds it to the timeline. Removing the
	/// placeholder cancels this.
	/// </summary>
	private async Task ImportMovieFromCaptureAsync( string srcPath, string dstPath, MovieTime time )
	{
		PendingSequenceBlock? pending = null;

		try
		{
			var json = await File.ReadAllTextAsync( srcPath );
			var node = Json.ParseToJsonObject( json );

			await MainThread.Wait();

			// Don't bother if the movie is empty

			if ( node[nameof( MovieResource.Compiled )] is not JsonObject compiled ) return;

			var title = Path.GetFileNameWithoutExtension( srcPath ).ToTitleCase();

			pending = new PendingSequenceBlock( (time, time + GetCapturedDuration( compiled )), title );

			_pendingImports[pending] = $"{title} Sequence";

			RestorePendingImports();
			TrackList.Update();

			var token = pending.CancellationToken;

			// Cloud assets referenced by the movie, like the prefabs of the game it was recorded in. MapInstance
			// loads its own map, but we download it here so it's ready, and the wait shows up as progress.

			var references = node["__references"]?.Deserialize<string[]>() ?? [];
			var maps = FindMapPackages( compiled );

			var stepCount = references.Length + maps.Length + 1f;
			var step = 0;

			foreach ( var ident in references )
			{
				pending.SetProgress( step / stepCount, $"Installing {ident}" );

				await InstallReferenceAsync( ident, f => pending.SetProgress( (step + f) / stepCount ), token );

				step++;
			}

			foreach ( var ident in maps )
			{
				pending.SetProgress( step / stepCount, $"Downloading {ident}" );

				await DownloadMapAsync( ident, token );

				step++;
			}

			pending.SetProgress( step / stepCount, "Loading" );

			var resource = await AddMovieAssetAsync( json, dstPath, token );

			token.ThrowIfCancellationRequested();

			if ( resource is null ) return;

			// Swap the placeholder for the real thing

			RemovePendingImport( pending );
			ImportMovie( resource, time );
		}
		catch ( OperationCanceledException ) when ( pending?.IsCancelled is true )
		{
			Log.Info( $"Cancelled importing movie \"{srcPath}\"." );
		}
		catch ( Exception ex )
		{
			Log.Warning( ex, "Exception when attempting to import a movie." );
		}
		finally
		{
			if ( pending is not null )
			{
				RemovePendingImport( pending );
			}
		}
	}

	/// <summary>
	/// Cancel importing a movie, and remove its placeholder.
	/// </summary>
	public void CancelImport( PendingSequenceBlock pending )
	{
		pending.Cancel();
		RemovePendingImport( pending );
	}

	/// <summary>
	/// Cancel importing any movies, like when this session is closed for good.
	/// </summary>
	internal void CancelAllImports()
	{
		foreach ( var pending in _pendingImports.Keys.ToArray() )
		{
			CancelImport( pending );
		}
	}

	private void RemovePendingImport( PendingSequenceBlock pending )
	{
		if ( !_pendingImports.Remove( pending ) ) return;

		foreach ( var track in Project.Tracks.OfType<ProjectSequenceTrack>().ToArray() )
		{
			if ( track.PendingBlock != pending ) continue;

			track.PendingBlock = null;

			if ( track.IsEmpty )
			{
				track.Remove();
			}
		}

		TrackList.Update();
	}

	/// <summary>
	/// Make sure there's a placeholder in the timeline for each movie being imported. They aren't saved, so
	/// need putting back after an undo / redo.
	/// </summary>
	private void RestorePendingImports()
	{
		foreach ( var (pending, trackName) in _pendingImports )
		{
			if ( Project.Tracks.OfType<ProjectSequenceTrack>().Any( x => x.PendingBlock == pending ) ) continue;

			Project.AddSequenceTrack( trackName ).PendingBlock = pending;
		}
	}

	private static async Task InstallReferenceAsync( string ident, Action<float> progress, CancellationToken token )
	{
		var package = await Package.FetchAsync( ident, false );

		token.ThrowIfCancellationRequested();

		if ( package is null )
		{
			Log.Warning( $"Movie references package '{ident}', which couldn't be found." );
			return;
		}

		try
		{
			// Skips anything already installed and up to date, which for a reference pinned to a revision
			// means having that exact revision

			var isPinned = Package.TryParseIdentParts( ident, out var parts ) && parts.version is not null;
			var skipIfInstalled = !isPinned || AssetSystem.IsCloudInstalled( package, exactVersion: true );

			await AssetSystem.InstallAsync( package, skipIfInstalled, progress, token );
		}
		catch ( AggregateException ex )
		{
			// Carry on with the rest, the movie might still mostly work

			Log.Warning( ex, $"Error installing package '{ident}' referenced by movie." );
		}
	}

	private static async Task DownloadMapAsync( string ident, CancellationToken token )
	{
		var package = await Package.FetchAsync( ident, false );

		token.ThrowIfCancellationRequested();

		if ( package is not { TypeName: "map" } ) return;

		// Can't cancel the download itself, but we can stop waiting for it

		await package.MountAsync().WaitAsync( token );
	}

	/// <summary>
	/// Copy a captured movie to Assets/, and load it.
	/// </summary>
	private static async Task<MovieResource?> AddMovieAssetAsync( string json, string dstPath, CancellationToken token )
	{
		var assetPath = Path.Combine( Sandbox.Project.Current.GetAssetsPath(), dstPath );

		Directory.CreateDirectory( Path.GetDirectoryName( assetPath )! );

		await File.WriteAllTextAsync( assetPath, json, token );
		await MainThread.Wait();

		var asset = AssetSystem.RegisterFile( assetPath );
		if ( asset is null )
		{
			Log.Warning( $"Failed to register movie asset at '{assetPath}'." );
			return null;
		}

		await asset.CompileIfNeededAsync();
		await MainThread.Wait();

		var resource = asset.LoadResource<MovieResource>();
		if ( resource is null )
		{
			Log.Warning( $"Failed to load MovieResource from asset '{assetPath}'." );
			return null;
		}

		await resource.WaitForLoadAsync();

		return resource;
	}

	/// <summary>
	/// End of the last block in a compiled movie's json, without needing any of its types to exist yet.
	/// </summary>
	private static MovieTime GetCapturedDuration( JsonNode compiled )
	{
		var duration = MovieTime.Zero;

		foreach ( var node in EnumerateNodes( compiled ) )
		{
			if ( node is not JsonObject obj || obj["TimeRange"] is not { } timeRangeNode ) continue;

			try
			{
				duration = MovieTime.Max( duration, timeRangeNode.Deserialize<MovieTimeRange>( EditorJsonOptions ).End );
			}
			catch ( JsonException )
			{
				// Not a block
			}
		}

		return duration.IsPositive ? duration : MovieTime.FromSeconds( 10d );
	}

	/// <summary>
	/// Package idents of maps loaded by recorded <see cref="MapInstance.MapName"/> properties.
	/// </summary>
	private static string[] FindMapPackages( JsonNode compiled )
	{
		var idents = new HashSet<string>( StringComparer.OrdinalIgnoreCase );

		foreach ( var node in EnumerateNodes( compiled ) )
		{
			if ( node is not JsonObject track ) continue;
			if ( track["Name"]?.GetValueKind() is not JsonValueKind.String ) continue;
			if ( track["Name"]!.GetValue<string>() != nameof( MapInstance.MapName ) ) continue;
			if ( track["Blocks"] is not JsonArray blocks ) continue;

			foreach ( var block in blocks )
			{
				if ( block?["Value"] is not JsonValue value || !value.TryGetValue<string>( out var mapName ) ) continue;

				// Paths to map files in the project don't need downloading

				if ( mapName.EndsWith( ".vmap" ) || mapName.EndsWith( ".vpk" ) || mapName.EndsWith( ".scene" ) ) continue;
				if ( !Package.TryParseIdentParts( mapName, out _ ) ) continue;

				idents.Add( mapName );
			}
		}

		return [.. idents];
	}

	private static IEnumerable<JsonNode> EnumerateNodes( JsonNode? node )
	{
		if ( node is null ) yield break;

		yield return node;

		switch ( node )
		{
			case JsonObject obj:
				foreach ( var (_, child) in obj )
				{
					foreach ( var descendant in EnumerateNodes( child ) ) yield return descendant;
				}
				break;

			case JsonArray array:
				foreach ( var child in array )
				{
					foreach ( var descendant in EnumerateNodes( child ) ) yield return descendant;
				}
				break;
		}
	}
}
