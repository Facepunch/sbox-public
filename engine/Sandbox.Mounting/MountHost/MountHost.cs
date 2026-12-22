using Sandbox.Diagnostics;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

namespace Sandbox.Mounting;


/// <summary>
/// Holds all of the AssetSource systems and acts as a single access point.
/// </summary>
internal class MountHost : IDisposable
{
	Logger Log = new Logger( "MountingSystem" );

	// Published on the main thread, read from any
	readonly Dictionary<string, BaseGameMount> Sources = new();
	readonly System.Threading.Lock SourcesLock = new();
	HashSet<string> PendingMounts = new();

	public ISteamIntegration Steam { get; init; }

	public bool IsDedicatedServer { get; init; }

	/// <summary>
	/// Every mount's settings by ident, including mounts that aren't loaded. Each mount holds on to its own entry.
	/// </summary>
	public Dictionary<string, MountSettings> Settings { get; } = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// A snapshot of the registered mounts. Safe from any thread.
	/// </summary>
	public IReadOnlyCollection<BaseGameMount> All
	{
		get
		{
			lock ( SourcesLock ) return Sources.Values.ToArray();
		}
	}

	/// <summary>
	/// Called after a mount was enabled or disabled, including when first-use indexing fails.
	/// </summary>
	internal Action<BaseGameMount> MountStateChanged;

	public MountHost( Configuration config )
	{
		Steam = config.SteamIntegration;
		IsDedicatedServer = config.IsDedicatedServer;
	}

	public void Dispose()
	{
		var sources = All.ToArray();

		foreach ( var e in sources )
		{
			if ( e is null ) continue;
			e.ShutdownInternal();
			e.Unregister();
		}

		lock ( SourcesLock ) Sources.Clear();
	}

	public void Initialize( Type targetType, BaseFileSystem projectFileSystem )
	{
		if ( Create( targetType, projectFileSystem ) is { } mount )
			Publish( mount );
	}

	/// <summary>
	/// The mount types an assembly defines.
	/// </summary>
	internal static Type[] GetMountTypes( Assembly assembly )
	{
		var assetSourceType = typeof( BaseGameMount );
		return assembly.GetTypes().Where( t => assetSourceType.IsAssignableFrom( t ) && !t.IsAbstract ).ToArray();
	}

	/// <summary>
	/// Construct a mount and run its <see cref="BaseGameMount.Initialize"/>, without registering it. Safe on a worker,
	/// several at once. Null if it failed, which is logged. Hand the result to <see cref="Publish"/> on the main thread.
	/// </summary>
	internal BaseGameMount Create( Type targetType, BaseFileSystem projectFileSystem )
	{
		BaseGameMount t = null;
		try
		{
			t = (BaseGameMount)Activator.CreateInstance( targetType );

			lock ( Settings ) t.Config = Settings.GetOrCreate( t.Ident );
			t.Register( projectFileSystem );
			t.InitializeInternal( this );

			return t;
		}
		catch ( Exception e )
		{
			t?.Unregister();
			Log.Error( $"Failed to initialize {targetType.Name}: {e}" );
			return null;
		}
	}

	/// <summary>
	/// Register a mount made by <see cref="Create"/>. False, and the mount is dropped, if one with its ident exists.
	/// </summary>
	internal bool Publish( BaseGameMount mount )
	{
		lock ( SourcesLock )
		{
			if ( !Sources.TryAdd( mount.Ident, mount ) )
			{
				Log.Error( $"Failed to initialize {mount.GetType().Name}: {mount.Ident} already exists" );
				mount.Unregister();
				return false;
			}
		}

		if ( PendingMounts.Remove( mount.Ident ) )
		{
			_ = mount.MountInternal();
		}

		return true;
	}

	/// <summary>
	/// Every mount's settings, copied, for writing out while mounts may still be initializing on workers.
	/// </summary>
	internal KeyValuePair<string, MountSettings>[] GetSettingsSnapshot()
	{
		lock ( Settings ) return Settings.ToArray();
	}

	/// <summary>
	/// Get an asset source by its ident
	/// </summary>
	public BaseGameMount GetSource( string ident )
	{
		lock ( SourcesLock ) return Sources.GetValueOrDefault( ident );
	}

	/// <summary>
	/// Mount this asset source
	/// </summary>
	public async Task Mount( string ident )
	{
		var source = GetSource( ident );
		if ( source is null || source.IsMounted )
			return;

		await source.MountInternal();
	}

	/// <summary>
	/// Mount this asset source
	/// </summary>
	public void Unmount( string ident )
	{
		var source = GetSource( ident );
		if ( source is null || !source.IsMounted )
			return;

		source.ShutdownInternal();
	}

	internal void RegisterTypes( Assembly assembly, BaseFileSystem projectFileSystem = null )
	{
		foreach ( var type in GetMountTypes( assembly ) )
		{
			Initialize( type, projectFileSystem );
		}

		PendingMounts.Clear();
	}

	/// <summary>
	/// Register mounts made by <see cref="Create"/> for one assembly, as <see cref="RegisterTypes"/> would have.
	/// </summary>
	internal void PublishAll( IEnumerable<BaseGameMount> mounts )
	{
		foreach ( var mount in mounts )
		{
			Publish( mount );
		}

		PendingMounts.Clear();
	}

	internal void UnregisterTypes( Assembly assembly )
	{
		KeyValuePair<string, BaseGameMount>[] sources;
		lock ( SourcesLock ) sources = Sources.ToArray();

		foreach ( var (ident, source) in sources )
		{
			if ( source.GetType().Assembly != assembly ) continue;

			if ( source.IsMounted )
			{
				PendingMounts.Add( ident );
			}

			source.ShutdownInternal();
			source.Unregister();
			lock ( SourcesLock ) Sources.Remove( ident );
		}
	}
}
