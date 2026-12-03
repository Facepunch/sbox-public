using System.Text.Json.Nodes;

namespace Sandbox;

public static partial class Cloud
{
	/// <summary>
	/// Resolve a primary asset to a loaded package
	/// </summary>
	public static Package ResolvePrimaryAsset( string assetPath )
	{
		assetPath = assetPath.NormalizeFilename( false );
		assetPath = assetPath.TrimStart( '/' );

		foreach ( var package in PackageManager.ActivePackages )
		{
			// compare paths in a case insensitive, slash insensitive way
			if ( string.Equals( package.Package.PrimaryAsset, assetPath, StringComparison.OrdinalIgnoreCase ) )
			{
				return package.Package;
			}
		}

		return null;
	}

	/// <summary>
	/// Resolve any asset to the loaded package that provides it: the package it's the primary asset of,
	/// otherwise a mounted package that ships it, like the model of a clothing package. Games are skipped,
	/// since their content is only there while that game is.
	/// </summary>
	internal static Package ResolveAssetPackage( string assetPath )
	{
		if ( ResolvePrimaryAsset( assetPath ) is { } primary )
			return primary;

		assetPath = assetPath.NormalizeFilename( false ).TrimStart( '/' );

		var compiledPath = assetPath.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) ? assetPath : $"{assetPath}_c";

		foreach ( var active in PackageManager.ActivePackages )
		{
			if ( active.Package is null || active.FileSystem is null ) continue;
			if ( string.Equals( active.Package.TypeName, "game", StringComparison.OrdinalIgnoreCase ) ) continue;

			if ( active.FileSystem.FileExists( compiledPath ) || active.FileSystem.FileExists( assetPath ) )
			{
				return active.Package;
			}
		}

		return null;
	}

	/// <summary>
	/// Given a json value, walk it and find paths, resolve them to packages
	/// </summary>
	public static Package[] ResolvePrimaryAssetsFromJson( JsonNode jso )
	{
		return ResolveAssetPackagesFromJson( [jso], ResolvePrimaryAsset );
	}

	/// <summary>
	/// Walk each json value and find paths, resolve them to the loaded packages that provide them.
	/// Each distinct path is only resolved once.
	/// </summary>
	/// <param name="nodes">Json values to walk.</param>
	/// <param name="resolve">Resolves a path to the package that provides it, or null, like
	/// <see cref="ResolvePrimaryAsset"/> or <see cref="ResolveAssetPackage"/>.</param>
	internal static Package[] ResolveAssetPackagesFromJson( IEnumerable<JsonNode> nodes, Func<string, Package> resolve )
	{
		HashSet<Package> packages = [];
		HashSet<string> seen = new( StringComparer.OrdinalIgnoreCase );

		foreach ( var node in nodes )
		{
			Sandbox.Json.WalkJsonTree( node, ( k, v ) =>
			{
				if ( !v.TryGetValue<string>( out var path ) )
					return v;

				// not a path if it has any of these characters in it
				// TODO: support mount:// ?
				if ( path.Contains( ',' ) ) return v;
				if ( path.Contains( ':' ) ) return v;
				if ( path.Contains( '\"' ) ) return v;
				if ( path.Contains( '\'' ) ) return v;

				// valid asset extensions are up to 8 characters
				var lastPeriod = path.LastIndexOf( '.' );
				if ( lastPeriod < 0 ) return v;
				if ( lastPeriod < path.Length - 9 ) return v;

				// cache before anything more expensive
				if ( !seen.Add( path ) ) return v;

				// more complete check for invalid paths,
				// so resolve doesn't need to sanitize
				if ( !BaseFileSystem.IsValidPath( path ) ) return v;

				if ( resolve( path ) is { } package )
					packages.Add( package );

				return v;
			} );
		}

		return [.. packages];
	}

	/// <summary>
	/// Given a json string, walk it and find paths, resolve them to packages
	/// </summary>
	public static Package[] ResolvePrimaryAssetsFromJson( string json )
	{
		return ResolvePrimaryAssetsFromJson( JsonNode.Parse( json ) );
	}
}
