using Sandbox.AssetCompiler.Resources;

namespace Sandbox.AssetCompiler;

/// <summary>
/// What a compile made and read, as the lines a content build's records are kept from: a header, one fact a line with its
/// fields separated by tabs, and whether it succeeded.
/// </summary>
public static class BuildReport
{
	const string Header = "buildreport\t1";

	static string Result( bool succeeded ) => succeeded ? "result\t1" : "result\t0";

	/// <param name="outputPath">Where each output was written.</param>
	public static List<string> Of( CompileSession session, bool succeeded, Func<CompiledOutput, string> outputPath )
	{
		var lines = new List<string> { Header };
		if ( !session.Options.Describing )
		{
			foreach ( var output in session.Outputs )
			{
				lines.Add( $"output\t{outputPath( output )}" );

				// What a child was made from its parent lists. The build compiled this one by itself if no parent did
				var last = ReferenceEquals( output, session.Outputs[^1] );
				if ( !output.IsChild || last ) AddInputs( lines, output.Info, output.InputPaths );
				AddDependencies( lines, output.Info );
			}
			foreach ( var read in session.Covered ) lines.Add( $"{Line( read.Special )}\t{read.Path}" );
		}

		foreach ( var read in session.Reads ) lines.Add( $"prereq\t{read.Source}\t{read.Compiled}{(read.OrderOnly ? "\torder" : "")}" );
		foreach ( var child in session.Declared ) lines.Add( $"source\t{child.Source}\t{CompileSession.Checksum( child.Data ):x8}\t{Convert.ToHexString( child.Data )}" );
		lines.Add( Result( succeeded ) );
		return lines;
	}

	/// <summary>The same facts for a file compiled before that's still current, or null if a file it made isn't there.</summary>
	public static List<string> Of( CompileOptions options, CheckResult existing, bool asChild )
	{
		var lines = new List<string> { Header, $"output\t{existing.CompiledPath}" };
		foreach ( var child in existing.Info.Children )
		{
			if ( options.Mounts.Find( child + "_c" ) is not { } made ) return null;
			lines.Add( $"output\t{made.FullPath}" );
		}

		var inputs = asChild ? existing.Info.Inputs.Concat( existing.Info.MoreInputs ) : existing.Info.Inputs;
		foreach ( var input in inputs )
		{
			var file = options.Mounts.Locate( input.Path, input.Mod );
			AddInput( lines, input, file.FullPath );

			if ( input.ReadSource is { } read )
				lines.Add( $"prereq\t{options.Mounts.Locate( read, input.Mod ).FullPath}\t{(input.Flags.HasFlag( InputFlags.Exists ) ? file.FullPath : "")}" );
		}
		AddDependencies( lines, existing.Info );
		lines.Add( Result( true ) );
		return lines;
	}

	public static List<string> Failed() => [Header, Result( false )];

	static void AddInputs( List<string> lines, EditInfo info, IReadOnlyList<string> paths )
	{
		var i = 0;
		foreach ( var input in info.Inputs.Concat( info.MoreInputs ) ) AddInput( lines, input, paths[i++] );
	}

	static void AddInput( List<string> lines, EditInput input, string path ) => lines.Add( $"input\t{(uint)input.Flags:x}\t{input.Checksum:x8}\t{path}" );

	static string Line( EditSpecial special ) => $"special\t{special.Compiler}\t{special.Data}\t{special.Fingerprint:x8}\t{special.Name}";

	static void AddDependencies( List<string> lines, EditInfo info )
	{
		foreach ( var special in info.Special ) lines.Add( Line( special ) );
		foreach ( var argument in info.Arguments ) lines.Add( $"arg\t{argument.Name}" );
	}
}
