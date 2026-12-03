namespace Facepunch.ShaderProc;

/// <summary>
/// Packs shader sources that don't ship as files into a C++ header native compiles in: every file under the folder
/// <c>engine/Definitions/shaders.def</c> names, by its path relative to that folder, encrypted (<see cref="CppPacker"/>).
/// </summary>
public static class Program
{
	/// <summary>Packs what <c>Definitions/shaders.def</c> under <paramref name="directory"/> (the engine folder) names.</summary>
	public static void Process( string directory, Action<string> log = null )
	{
		var defs = Definition.FromFile( Path.Combine( directory, "Definitions", "shaders.def" ) );
		var folder = Path.GetFullPath( Path.Combine( directory, defs.ShaderDir ) );
		if ( !Directory.Exists( folder ) ) throw new DirectoryNotFoundException( $"No shader folder to pack at {folder}" );

		var files = Collect( folder );
		var output = Path.GetFullPath( Path.Combine( directory, defs.Output ) );
		var written = Write( output, CppPacker.Header( files ) );

		(log ?? Console.WriteLine)( $"Packed {files.Count} shader source files into {output}{(written ? "" : " (unchanged)")}" );
	}

	/// <summary>Every file under <paramref name="folder"/>, by its path relative to it with forward slashes, in ordinal order.</summary>
	public static List<(string Name, byte[] Data)> Collect( string folder )
	{
		return Directory.EnumerateFiles( folder, "*", SearchOption.AllDirectories )
			.Select( f => (Name: Path.GetRelativePath( folder, f ).Replace( '\\', '/' ), Data: File.ReadAllBytes( f )) )
			.OrderBy( f => f.Name, StringComparer.Ordinal )
			.ToList();
	}

	/// <summary>Writes <paramref name="text"/> unless the file has it already, so native doesn't rebuild for nothing.</summary>
	static bool Write( string path, string text )
	{
		if ( File.Exists( path ) && File.ReadAllText( path ) == text ) return false;

		Directory.CreateDirectory( Path.GetDirectoryName( path ) );
		File.WriteAllText( path, text );
		return true;
	}
}
