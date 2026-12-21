using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sandbox;

/// <summary>
/// Loads the models and materials a block of JSON refers to on the resource system's threads, side by side, before it is
/// deserialized on the main thread, which would otherwise load each one there as it came to it (about a millisecond a model).
/// Only worth it where the main thread has nothing else to do meanwhile: alongside the main thread's own loads (a game's
/// resources loading in turn) it only competes with them.
/// </summary>
sealed class NativePreload : IDisposable
{
	/// <summary>
	/// The distinct model and material paths in these trees: string values ending in .vmdl or .vmat under a property whose
	/// name has "Model" or "Material" in it, or a reference's "Path". Safe on any thread.
	/// </summary>
	internal static HashSet<string> Paths( JsonNode root, IEnumerable<JsonNode> more = null )
	{
		var paths = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var stack = new Stack<JsonNode>();

		if ( root is not null ) stack.Push( root );
		if ( more is not null )
		{
			foreach ( var node in more )
			{
				if ( node is not null ) stack.Push( node );
			}
		}

		while ( stack.TryPop( out var node ) )
		{
			if ( node is JsonArray array )
			{
				foreach ( var item in array )
				{
					if ( item is JsonObject or JsonArray ) stack.Push( item );
				}

				continue;
			}

			if ( node is not JsonObject obj ) continue;

			foreach ( var (key, value) in obj )
			{
				if ( value is JsonObject or JsonArray )
				{
					stack.Push( value );
					continue;
				}

				if ( value is not JsonValue leaf || leaf.GetValueKind() != JsonValueKind.String ) continue;
				if ( !key.Contains( "Model", StringComparison.OrdinalIgnoreCase )
					&& !key.Contains( "Material", StringComparison.OrdinalIgnoreCase )
					&& !key.Equals( "Path", StringComparison.Ordinal ) ) continue;

				var path = leaf.GetValue<string>();
				if ( path.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) ) path = path[..^2];
				if ( KindOf( path ) is not null ) paths.Add( path );
			}
		}

		return paths;
	}

	static Type KindOf( string path )
	{
		if ( path.EndsWith( ".vmdl", StringComparison.OrdinalIgnoreCase ) ) return typeof( Model );
		if ( path.EndsWith( ".vmat", StringComparison.OrdinalIgnoreCase ) ) return typeof( Material );
		return null;
	}

	/// <summary>
	/// Starts loading each of <paramref name="paths"/> that isn't loaded yet and waits until they all are. Dispose what it
	/// returns once whatever needed them has its own references.
	/// </summary>
	internal static async Task<NativePreload> LoadAsync( IEnumerable<string> paths, Func<bool> isCurrent )
	{
		var preload = new NativePreload();
		preload.Start( paths );

		try
		{
			foreach ( var loader in preload.loaders )
			{
				await loader.WaitForLoad();
				if ( !isCurrent() ) break;
			}
		}
		catch
		{
			preload.Dispose();
			throw;
		}

		return preload;
	}

	readonly List<AsyncResourceLoader> loaders = [];
	readonly HashSet<string> started = new( StringComparer.OrdinalIgnoreCase );

	static readonly ProfileScope StartScope = new( "NativePreload.Start" );

	/// <summary>
	/// Starts loading each of these that isn't loaded or loading yet.
	/// </summary>
	void Start( IEnumerable<string> paths )
	{
		ThreadSafe.AssertIsMainThread();
		if ( paths is null ) return;

		using var scope = StartScope.Start();

		foreach ( var path in paths )
		{
			if ( !started.Add( path ) ) continue;
			if ( Mounting.MountUtility.IsMountPath( path ) ) continue;

			var kind = KindOf( path );
			if ( kind == typeof( Model ) && Game.Resources.Get<Model>( path ) is not null ) continue;
			if ( kind == typeof( Material ) && Game.Resources.Get<Material>( path ) is not null ) continue;

#pragma warning disable CA2000 // Kept in loaders, which Dispose lets go of.
			if ( AsyncResourceLoader.Load( path ) is { } loader )
				loaders.Add( loader );
#pragma warning restore CA2000
		}
	}

	/// <summary>
	/// Lets go of the loads. Whatever took a loaded resource keeps it.
	/// </summary>
	public void Dispose()
	{
		foreach ( var loader in loaders )
		{
			if ( ThreadSafe.IsMainThread ) loader.Dispose();
			else MainThread.QueueDispose( loader );
		}

		loaders.Clear();
	}
}
