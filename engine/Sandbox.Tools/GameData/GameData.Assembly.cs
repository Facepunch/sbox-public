using System.Collections.Concurrent;
using System.Reflection;

namespace Editor;

/// <summary>
/// Lets all tools know about any engine / game entities.
/// </summary>
public static partial class GameData
{
	/// <summary>
	/// This gets set when the assemblies are changed, which means we have fresh game data... maybe.
	/// This ultimately triggers a tools.gamedata.refresh on the next frame.
	/// </summary>
	internal static bool GameDataDirty { get; set; }

	/// <summary>
	/// Add this assembly to the console library, which will scan it for console commands and make them available.
	/// </summary>
	static internal async void AddAssembly( Assembly assembly )
	{
		if ( assembly == null )
			return;

		Add( Parse( assembly, await GetAssemblyPackage( assembly ) ) );
		GameDataDirty = true;
	}

	/// <summary>
	/// For a content worker, before any job: the classes the editor has, the engine's and those of the tools' and
	/// projects' assemblies, as the editor adds them.
	/// </summary>
	internal static void InitializeForCompiles( IEnumerable<Assembly> assemblies )
	{
		Initialize();
		foreach ( var assembly in assemblies ) Add( Parse( assembly, null ) );
	}

	/// <summary>
	/// Types that Hammer and ModelDoc should be aware of: entities, paths (always entities?), path nodes, model game data
	/// </summary>
	static ConcurrentBag<MapClass> Parse( Assembly assembly, Package package )
	{
		var toAdd = new ConcurrentBag<MapClass>();

		System.Threading.Tasks.Parallel.ForEach( assembly.GetTypes(), ( t ) =>
		{
			var hammer = t.HasAttribute( typeof( HammerEntityAttribute ), false ) || t.HasAttribute( typeof( PathNodeAttribute ), false );
			var modelDoc = t.HasAttribute( typeof( Sandbox.ModelEditor.GameDataAttribute ), false ) || t.GetInterface( "Sandbox.IModelBreakCommand" ) != null;

			if ( !hammer && !modelDoc )
				return;

			try
			{
				MapClass mapClass = hammer ? EntityParser.ParseType( t ) : ModelDocParser.ParseType( t );
				if ( mapClass == null ) return;

				mapClass.Assembly = assembly;
				mapClass.Package = package;

				toAdd.Add( mapClass );
			}
			catch ( System.Exception ex )
			{
				Log.Warning( ex, $"Failed to parse Hammer entity {t}, an exception occurred: {ex.Message}" );
			}
		} );

		return toAdd;
	}

	static void Add( IEnumerable<MapClass> classes )
	{
		var all = new List<MapClass>( InternalEntityClasses );
		foreach ( var mapClass in classes )
		{
			// If something has the same class name as an entity already there, ignore it
			if ( all.Any( e => e.Name == mapClass.Name ) )
			{
				// Log.Warning( $"Skipping {mapClass.Name} from {assembly}" ); // This will probably spam for packages that embed base entities
				continue;
			}

			all.Add( mapClass );
		}
		InternalEntityClasses = all;
	}

	/// <summary>
	/// Remove this assembly and its console commands.
	/// </summary>
	static internal void RemoveAssembly( Assembly assembly )
	{
		if ( assembly == null )
			return;

		InternalEntityClasses = [.. InternalEntityClasses.Where( x => x.Assembly != assembly )];

		GameDataDirty = true;
	}

	[EditorEvent.Frame]
	static internal void RunFrame()
	{
		if ( GameDataDirty )
		{
			GameDataDirty = false;
			EditorEvent.Run( "tools.gamedata.refresh" );
		}
	}

	static async Task<Package> GetAssemblyPackage( Assembly assembly )
	{
		var name = assembly.GetName().Name;

		//
		// Some entities (lights) come from Sandbox.Game and don't have a package
		//
		if ( !name.StartsWith( "package." ) )
		{
			return null;
		}

		var ident = name[8..];

		// Editor assemblies are named {org}.{ident}.editor
		if ( ident.EndsWith( ".editor" ) && !Package.TryParseIdentParts( ident, out _ ) )
			ident = ident[..^".editor".Length];

		// Not a package, e.g. toolbase
		if ( !Package.TryParseIdentParts( ident, out _ ) )
			return null;

		return await Package.Fetch( ident, true );
	}
}
