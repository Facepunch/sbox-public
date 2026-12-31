using System.Globalization;

namespace Sandbox.AssetCompiler.Sources;

/// <summary>Which meshes of a file are used.</summary>
/// <param name="ExcludeByDefault">Only the exceptions are used, rather than everything but those.</param>
/// <param name="Exceptions">
/// Names of meshes, either as the file has them or as ModelDoc shows them: with anything but letters and digits as
/// underscores, and numbered where that makes two the same.
/// </param>
public sealed record ImportFilter( bool ExcludeByDefault, IReadOnlyCollection<string> Exceptions )
{
	public List<SourceMesh> Choose( SourceScene scene )
	{
		var exceptions = Exceptions.ToHashSet( StringComparer.OrdinalIgnoreCase );
		var shown = ShownNames( scene );
		return [.. scene.Meshes.Where( ( mesh, i ) => (exceptions.Contains( mesh.Name ) || exceptions.Contains( shown[i] )) == ExcludeByDefault )];
	}

	/// <summary>What ModelDoc calls each mesh of a file.</summary>
	public static string[] ShownNames( SourceScene scene )
	{
		var taken = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		return [.. scene.Meshes.Select( x => Unique( Clean( x.Name ), taken ) )];
	}

	static string Clean( string name ) => string.IsNullOrEmpty( name ) ? "Node" : string.Concat( name.Select( x => char.IsAsciiLetterOrDigit( x ) || x is '_' or '@' ? x : '_' ) );

	/// <summary>Adds a name to those taken, counting on from the number at its end if it's one of them already.</summary>
	static string Unique( string name, HashSet<string> taken )
	{
		if ( taken.Add( name ) ) return name;

		var start = name.Length;
		while ( start > 0 && char.IsAsciiDigit( name[start - 1] ) ) start--;
		while ( start < name.Length && name[start] == '0' ) start++;
		var number = long.TryParse( name.AsSpan( start ), CultureInfo.InvariantCulture, out var last ) ? last : 0;
		while ( true )
		{
			var next = $"{name[..start]}{++number}";
			if ( taken.Add( next ) ) return next;
		}
	}
}
