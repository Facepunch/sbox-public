using Sandbox.Mounting;
using System;
using System.IO;
using System.Threading.Tasks;
using MountDirectory = Sandbox.Mounting.Directory;

namespace Sandbox;

/// <summary>
/// Manual editor commands for refreshing the model, prefab and entity spawnicons shipped in the bake cache.
/// </summary>
internal sealed class SpawnIconBake( BakeCacheWriter cache )
{
	int written;
	int failed;
	int empty;

	static bool CanBake()
	{
		if ( BakeCacheWriter.IsSupported )
			return true;

		Log.Warning( "Run the bake in a developer build of the editor." );
		return false;
	}

	[ConCmd( "bake_spawnicons_addons", ConVarFlags.Protected, Help = "Bake models from addons/content and addons/sandbox, the prefabs in local spawnlists and the local Sandbox entities into core/bake.cache." )]
	internal static async Task BakeAddons()
	{
		if ( !CanBake() )
			return;

		try
		{
			using var writer = BakeCacheWriter.Open();
			var bake = new SpawnIconBake( writer );
			await bake.RenderAddons();
			await Task.Run( writer.Save );
			Log.Info( $"Baked {bake.written} spawnicons to game/core/bake.cache. {bake.failed} failed." );
		}
		catch ( Exception e )
		{
			Log.Error( e, "Spawnicon bake could not be saved." );
		}
	}

	[ConCmd( "bake_spawnicons_mounts", ConVarFlags.Protected, Help = "Bake models and NPC, weapon and item prefabs from the named game mounts, or every installed one, into core/bake.cache. Saves after each mount." )]
	internal static async Task BakeMounts( params string[] idents )
	{
		if ( !CanBake() )
			return;

		var mounts = MountDirectory.GetAll().ToArray();
		if ( idents.Length == 0 )
		{
			var missing = mounts.Where( x => !x.Available ).Select( x => x.Title ).Order();
			Log.Info( $"Skipping mounts that aren't installed: {string.Join( ", ", missing )}" );
		}
		else
		{
			foreach ( var unknown in idents.Where( x => !mounts.Any( m => m.Ident.Equals( x, StringComparison.OrdinalIgnoreCase ) ) ) )
				Log.Warning( $"Unknown mount '{unknown}'." );

			mounts = mounts.Where( x => idents.Contains( x.Ident, StringComparer.OrdinalIgnoreCase ) ).ToArray();
			foreach ( var missing in mounts.Where( x => !x.Available ) )
				Log.Warning( $"{missing.Title} isn't installed." );
		}

		var total = 0;
		foreach ( var info in mounts.Where( x => x.Available ) )
		{
			total += await BakeMount( info );
			LogMemory( info.Title );
		}

		Log.Info( $"Baked {total} mount spawnicons to game/core/bake.cache." );
	}

	/// <summary>
	/// Bake one mount and save it straight away, so a later failure doesn't lose it. The mount is
	/// unmounted afterwards to release what it loaded.
	/// </summary>
	static async Task<int> BakeMount( MountInfo info )
	{
		try
		{
			var mount = await MountForBake( info );
			if ( mount is null ) return 0;

			var models = mount.GetAll( ResourceType.Model ).Select( x => x.Path ).ToArray();
			var prefabs = SpawnablePrefabs( mount );

			using var writer = BakeCacheWriter.Open();
			var bake = new SpawnIconBake( writer );
			Log.Info( $"Baking {models.Length} models and {prefabs.Length} NPCs, weapons and items from {info.Title}..." );
			await bake.RenderAll( models, $"{info.Title} models" );
			await bake.RenderAll( prefabs, $"{info.Title} NPCs, weapons and items" );
			await Task.Run( writer.Save );
			return bake.written;
		}
		catch ( Exception e )
		{
			Log.Error( e, $"Spawnicons for {info.Title} could not be saved." );
			return 0;
		}
		finally
		{
			await ReleaseMount( info );
		}
	}

	/// <summary>
	/// Collect what the unmounted game left behind and give the memory back: the engine's low-latency GC mode skips
	/// full blocking collections, so a bake across every mount otherwise holds onto it.
	/// </summary>
	static void LogMemory( string after )
	{
		GC.Collect( GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true );
		GC.WaitForPendingFinalizers();
		var live = GC.GetTotalMemory( false ) >> 20;
		var process = System.Diagnostics.Process.GetCurrentProcess().PrivateMemorySize64 >> 20;
		Log.Info( $"Memory after {after}: {live} MB live managed, {process} MB process." );
	}

	static async Task<BaseGameMount> MountForBake( MountInfo info )
	{
		try
		{
			var mount = await MountDirectory.Mount( info.Ident );
			if ( mount?.IsMounted == true ) return mount;

			Log.Warning( $"Couldn't mount {info.Title} for the spawnicon bake." );
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Skipping {info.Title} in the spawnicon bake." );
		}

		return null;
	}

	/// <summary>
	/// The prefabs a mount builds for the spawn menu's NPC, weapon and item tabs (<see cref="MountedPrefabs"/>).
	/// </summary>
	static string[] SpawnablePrefabs( BaseGameMount mount )
	{
		string[] tags = [MountedPrefabs.NpcTag, MountedPrefabs.WeaponTag, MountedPrefabs.ItemTag];
		return mount.GetAll( ResourceType.PrefabFile )
			.Where( x => tags.Any( x.Tags.Contains ) )
			.Select( x => x.Path )
			.ToArray();
	}

	static async Task ReleaseMount( MountInfo info )
	{
		try
		{
			await EditorUtility.Mounting.UnmountForSession( info.Ident );
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Couldn't unmount {info.Title} after the spawnicon bake." );
		}
	}

	async Task RenderAddons()
	{
		var sandbox = Editor.FileSystem.Root.GetFullPath( "/addons/sandbox/Assets" );
		if ( Project.Current?.GetAssetsPath()?.NormalizeFilename() != sandbox.NormalizeFilename() )
			throw new InvalidOperationException( "Open addons/sandbox/sandbox.sbproj so its models and materials are mounted." );

		var content = Editor.FileSystem.Root.GetFullPath( "/addons/content/Assets" );
		var models = AddonModels( sandbox ).Concat( AddonModels( content ) ).Distinct().ToArray();
		Log.Info( $"Baking {models.Length} addon models..." );
		await RenderAll( models, "Addon models" );

		var prefabs = SpawnlistPrefabs();
		Log.Info( $"Baking {prefabs.Length} spawnlist prefabs..." );
		await RenderAll( prefabs, "Spawnlist prefabs" );

		var entities = AddonEntities( sandbox );
		Log.Info( $"Baking {entities.Length} Sandbox entities..." );
		await RenderAll( entities, "Sandbox entities" );
	}

	/// <summary>
	/// The addon's entities, weapons and NPCs the spawn menu lists, leaving out ones from installed packages. One that
	/// needs a mounted game gets its icon from that game at runtime instead.
	/// </summary>
	static string[] AddonEntities( string root )
	{
		return ResourceLibrary.GetAll<ScriptedEntity>()
			.Where( x => string.IsNullOrEmpty( x.RequiredMount ) && File.Exists( Path.Combine( root, x.ResourcePath ) ) )
			.Select( x => x.ResourcePath )
			.Distinct( StringComparer.OrdinalIgnoreCase )
			.ToArray();
	}

	static string[] SpawnlistPrefabs()
	{
		return ResourceLibrary.GetAll<SpawnlistResource>()
			.Where( x => !x.IsRemote )
			.SelectMany( x => x.Items ?? [] )
			.Where( x => x?.Prefab is not null )
			.Select( x => x.Prefab.ResourcePath )
			.Distinct( StringComparer.OrdinalIgnoreCase )
			.ToArray();
	}

	static IEnumerable<string> AddonModels( string root )
	{
		foreach ( var file in System.IO.Directory.EnumerateFiles( root, "*.vmdl*", SearchOption.AllDirectories ) )
		{
			var path = Path.GetRelativePath( root, file ).NormalizeFilename( false );
			if ( path.EndsWith( "_c" ) ) path = path[..^2];
			if ( path.EndsWith( ".vmdl" ) ) yield return path;
		}
	}

	async Task RenderAll( IEnumerable<string> paths, string label )
	{
		var (writtenBefore, failedBefore, emptyBefore) = (written, failed, empty);
		var timer = System.Diagnostics.Stopwatch.StartNew();
		await EditorUtility.RenderSpawnIconsAsync( paths, icon =>
		{
			if ( icon.Error is not null )
			{
				Log.Warning( $"Couldn't bake '{icon.Path}': {icon.Error.Message}" );
				failed++;
				return;
			}

			if ( icon.Image is null )
			{
				empty++;
				return;
			}

			cache.Set( icon.Key, icon.Image );
			written++;
			if ( written % 100 == 0 ) Log.Info( $"Baked {written} spawnicons..." );
		} );

		var count = written - writtenBefore;
		Log.Info( $"{label}: {count} spawnicons baked, {failed - failedBefore} failed, {empty - emptyBefore} with nothing to draw, {count / Math.Max( timer.Elapsed.TotalSeconds, 0.001 ):F0}/s." );
	}
}
