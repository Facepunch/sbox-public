namespace Sandbox.ShaderCompiler;

/// <summary>Where a converted module's code came from.</summary>
public enum ConversionSource
{
	/// <summary>A VFX <c>.shader</c>'s text (the editor's upgrade, a project's shader).</summary>
	Vfx,

	/// <summary>The source an older engine's compiler embedded in a package's <c>.shader_c</c>.</summary>
	Embedded,

	/// <summary>A stand-in (<see cref="PassConverter.StandIn"/>): the file has no embedded source to convert, or it's damaged.</summary>
	StandIn,

	/// <summary>Nothing: no source and no stand-in, so there's no module.</summary>
	None,
}

/// <summary>
/// What converting a shader to a pass module did, as one result for everything that converts or reports it: the device
/// drawing a package's shader, the shader corpus and the editor's upgrade. Where the code came from (and why a file's
/// embedded source couldn't be used: missing and damaged are told apart), each include the module reads with where it was
/// found (or that it wasn't), the stages dropped, the includes a stand-in stands for, and the combinations compiled to
/// check it. See docs/reference/borealis-pass-modules.md.
/// </summary>
public sealed partial record ConversionReport
{
	/// <summary>The shader's name (its file).</summary>
	public string Shader { get; init; }

	/// <summary>Where the module's code came from.</summary>
	public ConversionSource Source { get; init; }

	/// <summary>
	/// Why the file's embedded source wasn't used, or null: it has none (an older compiler's, or left out), or its block is
	/// there but can't be read (a damaged file), which are told apart.
	/// </summary>
	public string SourceProblem { get; init; }

	/// <summary>Why there's no module (<see cref="PassConverter.RefuseEmbedded"/>), or null.</summary>
	public string Refused { get; init; }

	/// <summary>The module's text, or null without one.</summary>
	public string Module { get; init; }

	/// <summary>The module's notes (<see cref="PassConverter.Notes"/>): what the conversion left out or stood in for.</summary>
	public IReadOnlyList<string> Notes { get; init; } = [];

	/// <summary>The includes the module's own text names, each with the file it reads (null where none is found).</summary>
	public IReadOnlyList<(string Include, string Path)> Includes { get; init; } = [];

	/// <summary>The programs dropped (<c>GS</c>, <c>HS</c>, <c>DS</c>): their stages draw nothing of their own.</summary>
	public IReadOnlyList<string> DroppedStages { get; init; } = [];

	/// <summary>The includes no file was found for that a stand-in in <c>sbox/standins</c> stands for.</summary>
	public IReadOnlyList<string> StoodIn { get; init; } = [];

	/// <summary>
	/// Why the module's vertex and pixel stages have no GPU-driven form, so its draws stay CPU-driven (<see cref="EmbeddedGpuDriven.Refuse"/>,
	/// told at conversion); null when they have one, or the reason is only found compiling it.
	/// </summary>
	public string GpuDrivenRefused { get; init; }

	/// <summary>The combinations compiled to check it (empty until something checks it), by stage.</summary>
	public IReadOnlyList<(StageKind Stage, IReadOnlyDictionary<string, int> Values)> Checked { get; init; } = [];

	/// <summary>
	/// The report of a converted module (<paramref name="module"/>; null for none), its includes resolved in
	/// <paramref name="includeFolders"/> as the compiler resolves them.
	/// </summary>
	public static ConversionReport Of( string shader, ConversionSource source, string module, IReadOnlyList<string> includeFolders, string sourceProblem = null, string refused = null )
	{
		var notes = module is null ? [] : PassConverter.Notes( module ).ToList();
		var includes = new List<(string, string)>();
		if ( module is not null )
		{
			foreach ( var name in PassPreprocessor.IncludeNames( module ).Distinct( StringComparer.OrdinalIgnoreCase ) )
			{
				var path = name.Replace( '\\', '/' );
				// Each folder, then its legacy include set (LegacyShaders), which converted modules compile against
				var found = (includeFolders ?? []).SelectMany( f => new[] { System.IO.Path.Combine( f, path ), System.IO.Path.Combine( f, LegacyShaders.Folder, path ) } )
					.Select( System.IO.Path.GetFullPath ).FirstOrDefault( LegacyShaders.Exists );
				includes.Add( (name, found) );
			}
		}

		var dropped = notes.Select( n => DroppedStage().Match( n ) ).Where( m => m.Success ).Select( m => m.Groups["program"].Value ).ToList();
		var refusedNote = notes.FirstOrDefault( n => n.StartsWith( PassConverter.GpuDrivenRefusedNote, StringComparison.Ordinal ) )?[PassConverter.GpuDrivenRefusedNote.Length..];
		return new ConversionReport
		{
			Shader = shader,
			Source = source,
			SourceProblem = sourceProblem,
			Refused = refused,
			Module = module,
			Notes = notes,
			Includes = includes,
			DroppedStages = dropped,
			StoodIn = [.. notes.Select( n => StoodInNote().Match( n ) ).Where( m => m.Success ).Select( m => m.Groups["include"].Value )],
			GpuDrivenRefused = refusedNote ?? (dropped.Count > 0 ? $"it has a {dropped[0]} program" : null),
		};
	}

	/// <summary>Everything the report says that a creator would want told, one line each: nothing for a clean conversion.</summary>
	public IEnumerable<string> Findings()
	{
		if ( SourceProblem is not null ) yield return SourceProblem;
		if ( Refused is not null ) yield return $"not converted: {Refused}";
		foreach ( var note in Notes ) yield return note;
		foreach ( var (include, path) in Includes )
		{
			if ( path is null ) yield return $"{include} isn't found";
		}
	}

	/// <summary>The report on one line: where the code came from, then its findings.</summary>
	public override string ToString()
	{
		var what = Source switch
		{
			ConversionSource.Embedded => "embedded source",
			ConversionSource.StandIn => "stand-in",
			ConversionSource.Vfx => "VFX source",
			_ => "no module",
		};
		var findings = Findings().ToList();
		var checkedText = Checked.Count > 0 ? $", {Checked.Count} combination{(Checked.Count == 1 ? "" : "s")} checked" : "";
		return $"{Shader}: {what}{checkedText}{(findings.Count > 0 ? ": " + string.Join( "; ", findings ) : "")}";
	}

	[System.Text.RegularExpressions.GeneratedRegex( @"\((?<program>GS|HS|DS)\) is dropped" )]
	private static partial System.Text.RegularExpressions.Regex DroppedStage();

	[System.Text.RegularExpressions.GeneratedRegex( @"^(?<include>\S+) isn't there: a stand-in" )]
	private static partial System.Text.RegularExpressions.Regex StoodInNote();
}
