namespace Facepunch.ShaderProc;

/// <summary>
/// <c>engine/Definitions/shaders.def</c>: the folder whose every file is packed (<c>shaderdir</c>) and the C++ header they're
/// packed into (<c>output</c>), each relative to the engine folder.
/// </summary>
public class Definition
{
	public string ShaderDir { get; private set; }
	public string Output { get; private set; }

	public static Definition FromFile( string filename )
	{
		var d = new Definition();
		foreach ( var raw in File.ReadAllLines( filename ) )
		{
			var line = raw.Trim();
			if ( line.Length == 0 || line.StartsWith( "//", StringComparison.Ordinal ) ) continue;

			var space = line.IndexOf( ' ' );
			if ( space < 0 ) throw new Exception( $"{filename}: expected a name and a quoted value: {line}" );

			var value = line[(space + 1)..].Trim();
			if ( value.Length < 2 || value[0] != '"' || value[^1] != '"' ) throw new Exception( $"{filename}: malformed value: {line}" );
			value = value[1..^1];

			switch ( line[..space] )
			{
				case "shaderdir": d.ShaderDir = value; break;
				case "output": d.Output = value; break;
				default: throw new Exception( $"{filename}: unknown definition: {line}" );
			}
		}

		if ( d.ShaderDir is null || d.Output is null ) throw new Exception( $"{filename}: needs shaderdir and output" );
		return d;
	}
}
