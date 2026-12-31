using Sandbox.AssetCompiler.Resources;
using System;
using System.Threading;

namespace Editor;

internal static partial class AssetDatabase
{
	static readonly ProfileScope ReadDependenciesScope = new( "AssetDatabase.ReadDependencies" );

	/// <summary>
	/// What each asset's compiled file says it's made from and uses, and the other way around by name. Any thread, with
	/// <see cref="dependencyLock"/>.
	/// </summary>
	static readonly Dictionary<FileAsset, CompiledInfo> dependencies = new();
	static readonly Dictionary<string, HashSet<FileAsset>> usersByName = new( StringComparer.OrdinalIgnoreCase );
	static readonly Dictionary<string, HashSet<FileAsset>> parentsByName = new( StringComparer.OrdinalIgnoreCase );
	static readonly Dictionary<string, HashSet<FileAsset>> readersByName = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// Assets whose compiled files haven't been read since they changed.
	/// </summary>
	static readonly HashSet<FileAsset> unread = [];

	static readonly Lock dependencyLock = new();

	static void DependenciesChanged( FileAsset asset )
	{
		if ( !LoadsDependencies || !asset.AssetType.HasDependencies ) return;
		lock ( dependencyLock ) unread.Add( asset );
	}

	/// <summary>
	/// Reads every compiled file that changed.
	/// </summary>
	public static void ReadDependencies()
	{
		lock ( dependencyLock )
		{
			if ( unread.Count == 0 ) return;

			using var timing = ReadDependenciesScope.Start();
			var read = unread.ToList();
			unread.Clear();
			foreach ( var (asset, info) in read.AsParallel().Select( x => (x, ReadInfo( x )) ).ToList() ) SetInfo( asset, info );
		}
	}

	static CompiledInfo ReadInfo( FileAsset asset )
	{
		if ( asset.CompiledFile is not { } file ) return null;
		return AssetType.IsPackedMap( file.RelativePath ) ? ReadPackedMap( file.FullPath, asset.ResourceName ) : CompiledInfo.Read( file.FullPath );
	}

	/// <summary>
	/// What a map's compiled file in its package says, without what the package has of it.
	/// </summary>
	internal static CompiledInfo ReadPackedMap( string path, string name )
	{
		try
		{
			using var package = Borealis.Source2.Resources.VpkFile.Open( path );
			if ( package.Read( name + "_c" ) is not { } map || CompiledInfo.Read( map ) is not { } info ) return null;
			return info with { References = [.. info.References.Where( x => !package.Contains( x + "_c" ) )] };
		}
		catch ( Exception e ) when ( e is System.IO.IOException or UnauthorizedAccessException or System.IO.InvalidDataException )
		{
			Log.Warning( $"{path} can't be read: {e.Message}" );
			return null;
		}
	}

	static void SetInfo( FileAsset asset, CompiledInfo info )
	{
		static void Remove( Dictionary<string, HashSet<FileAsset>> byName, IEnumerable<string> names, FileAsset asset )
		{
			foreach ( var name in names )
			{
				if ( byName.TryGetValue( name, out var users ) && users.Remove( asset ) && users.Count == 0 ) byName.Remove( name );
			}
		}

		static void Add( Dictionary<string, HashSet<FileAsset>> byName, IEnumerable<string> names, FileAsset asset )
		{
			foreach ( var name in names )
			{
				if ( !byName.TryGetValue( name, out var users ) ) byName[name] = users = [];
				users.Add( asset );
			}
		}

		if ( dependencies.Remove( asset, out var before ) )
		{
			Remove( usersByName, before.References, asset );
			Remove( parentsByName, before.Info?.Children ?? [], asset );
			Remove( readersByName, before.Info?.Reads ?? [], asset );
		}

		if ( info is null ) return;
		dependencies[asset] = info;
		Add( usersByName, info.References, asset );
		Add( parentsByName, info.Info?.Children ?? [], asset );
		Add( readersByName, info.Info?.Reads ?? [], asset );
	}

	/// <summary>
	/// What an asset's compiled file says about itself, or null if there's none.
	/// </summary>
	public static CompiledInfo InfoOf( FileAsset asset )
	{
		lock ( dependencyLock )
		{
			if ( unread.Remove( asset ) ) SetInfo( asset, ReadInfo( asset ) );
			return dependencies.GetValueOrDefault( asset );
		}
	}

	/// <summary>
	/// The names of the resources an asset's compiled file has loaded with it.
	/// </summary>
	public static IReadOnlyList<string> ReferenceNames( FileAsset asset ) => InfoOf( asset )?.References ?? [];

	public static List<Asset> References( FileAsset asset, bool deep ) => Follow( asset, deep, x => ReferenceNames( x ).Select( Find ) );

	/// <summary>
	/// The assets whose files its compile read.
	/// </summary>
	public static List<Asset> CompileInputs( FileAsset asset ) => Follow( asset, false, x => (InfoOf( x )?.Info?.Inputs ?? []).Select( input => Find( input.Path ) ) );

	public static List<Asset> Users( FileAsset asset, bool deep )
	{
		ReadDependencies();
		return Follow( asset, deep, x => Named( usersByName, x ) );
	}

	/// <summary>
	/// The files besides its source that an asset's compiled file was made from, by their paths in the mounts, with those
	/// of what was generated for it.
	/// </summary>
	public static IEnumerable<string> InputFiles( FileAsset asset )
	{
		if ( InfoOf( asset )?.Info is not { } info ) return [];
		var generated = info.Reads.Select( Find ).Where( x => x?.IsTrivialChild == true );
		return info.MoreInputs.Select( x => x.Path ).Concat( generated.SelectMany( InputFiles ) );
	}

	/// <summary>
	/// The assets whose compiles made this one, or had it made for them.
	/// </summary>
	public static List<Asset> Parents( FileAsset asset, bool deep )
	{
		ReadDependencies();
		return Follow( asset, deep, x => x.IsTrivialChild ? Named( parentsByName, x ).Concat( Named( readersByName, x ) ) : Named( parentsByName, x ) );
	}

	static FileAsset[] Named( Dictionary<string, HashSet<FileAsset>> byName, FileAsset asset )
	{
		lock ( dependencyLock ) return byName.TryGetValue( asset.ResourceName, out var found ) ? [.. found] : [];
	}

	static List<Asset> Follow( FileAsset asset, bool deep, Func<FileAsset, IEnumerable<FileAsset>> next )
	{
		var seen = new HashSet<FileAsset> { asset };
		var found = new List<Asset>();
		var look = new Queue<FileAsset>( seen );
		while ( look.TryDequeue( out var from ) )
		{
			foreach ( var to in next( from ) )
			{
				if ( to is null || !seen.Add( to ) ) continue;
				found.Add( to );
				if ( deep ) look.Enqueue( to );
			}
		}
		return found;
	}
}
