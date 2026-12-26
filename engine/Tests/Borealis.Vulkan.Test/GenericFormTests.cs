using Borealis.Backend;
using Borealis.Content;
using Borealis.Slang;
using System.IO;

namespace BorealisVulkanTests;

/// <summary>
/// Pass modules' generic forms (<see cref="GenericCombos"/>, <see cref="PassModule.Generic"/>): the stand-in a <c>.shader</c>
/// draw draws with while its own variant or pipeline is made, whose dynamic combos are read at run time and whose pixel stage
/// drops what it discards by its coverage.
/// </summary>
[TestClass]
public class GenericFormTests
{
	static string Core => ContentFiles.FindGame().Roots.FirstOrDefault( r => File.Exists( Path.Combine( r, "shaders", "sbox", "pass.slangh" ) ) );

	/// <summary>The engine's own shaders drawn every frame, the stages whose generic form differs, and whether the pixel stage discards.</summary>
	static readonly (string Shader, StageKind[] Stages, bool Discards)[] EngineShaders =
	[
		("ui/ui_cssbox_batched.shader", [StageKind.Vertex, StageKind.Pixel], true),
		("ui/ui_backdropfilter.shader", [StageKind.Pixel], false),
		("postprocess/pp_uber.shader", [StageKind.Pixel], false),
		("sprite/sprite_ps.shader", [StageKind.Vertex, StageKind.Pixel], true),
		("line.shader", [StageKind.Pixel], true),
	];

	static (PassModule Module, SlangCompiler Compiler) Read( string shader )
	{
		var core = Core;
		if ( core is null ) Missing.Content( "No game content with pass modules" );
		var native = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );
		if ( !File.Exists( Path.Combine( native, EngineFolders.Library( "slang" ) ) ) ) Missing.Content( "The engine's Slang isn't built" );
		var shaders = Path.Combine( core, "shaders" );
		return (PassModule.Read( Path.Combine( shaders, shader ), [Path.GetDirectoryName( Path.Combine( shaders, shader ) ), shaders] ), new SlangCompiler( native, [shaders] ));
	}

	/// <summary>
	/// Each engine shader's generic form compiles with its other combos keyed, reads its combos from int <c>$Globals</c>
	/// members bound to the combos' attributes, and a pixel stage that discards has no kill or demote in its generic form
	/// (AMD's fast links ignore them) and writes its coverage instead.
	/// </summary>
	[TestMethod]
	public void EngineShadersHaveAGenericFormThatCompiles()
	{
		var problems = new List<string>();
		foreach ( var (shader, stages, discards) in EngineShaders )
		{
			var (module, compiler) = Read( shader );
			foreach ( var stage in stages )
			{
				if ( module.Generic( stage ) is not { } form )
				{
					problems.Add( $"{shader} {stage}: no generic form" );
					continue;
				}

				if ( Environment.GetEnvironmentVariable( "GENERIC_DUMP" ) is { Length: > 0 } dump )
				{
					Directory.CreateDirectory( dump );
					File.WriteAllText( Path.Combine( dump, $"{Path.GetFileNameWithoutExtension( shader )}.{stage}.slang" ), form.Module.Text );
				}

				try
				{
					// The stage's other combos at their first values, as a draw's variant keys them
					var values = module.Combos( stage ).Where( c => !form.Runtime.Contains( c.Name ) ).ToDictionary( c => c.Name, c => c.Min );
					var compiled = compiler.CompilePass( form.Module, stage, values ).Stage;
					var members = compiled.Globals?.Members ?? [];
					foreach ( var member in members.Where( m => GenericCombos.IsMember( m.Name, out _ ) ) )
					{
						GenericCombos.IsMember( member.Name, out var combo );
						if ( member.Attribute != combo || member.Kind != ScalarKind.Int ) problems.Add( $"{shader} {stage}: {member.Name} is bound to {member.Attribute} as {member.Kind}" );
					}

					Console.WriteLine( $"{shader} {stage}: reads {string.Join( ", ", form.Runtime )} at run time" );
					if ( stage != StageKind.Pixel ) continue;

					var (kills, coverage) = Scan( compiled.Spirv );
					if ( kills > 0 ) problems.Add( $"{shader}: its generic pixel stage discards ({kills} kills)" );
					if ( discards && !coverage ) problems.Add( $"{shader}: its generic pixel stage writes no coverage" );
					if ( discards && Scan( compiler.CompilePass( module, stage, module.Combos( stage ).ToDictionary( c => c.Name, c => c.Min ) ).Stage.Spirv ).Kills == 0 ) problems.Add( $"{shader}: its own pixel stage doesn't discard" );
				}
				catch ( Exception e )
				{
					problems.Add( $"{shader} {stage}: {e.Message}" );
				}
			}
		}

		Assert.AreEqual( 0, problems.Count, string.Join( "\n", problems ) );
	}

	/// <summary>A pixel stage's kills (OpKill, OpTerminateInvocation, OpDemoteToHelperInvocation), and whether it writes SampleMask.</summary>
	static (int Kills, bool Coverage) Scan( byte[] spirv )
	{
		var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>( spirv );
		int kills = 0;
		var coverage = false;
		for ( int i = 5; i < words.Length; )
		{
			var op = words[i] & 0xFFFF;
			var count = (int)(words[i] >> 16);
			if ( op is 252 or 4416 or 5380 ) kills++;

			// OpDecorate x BuiltIn SampleMask
			if ( op == 71 && count >= 4 && words[i + 2] == 11 && words[i + 3] == 20 ) coverage = true;
			i += Math.Max( count, 1 );
		}

		return (kills, coverage);
	}

	/// <summary>
	/// A pixel stage's generic form drops what it discards by its coverage: <c>discard</c> and <c>clip</c> only note it, and the
	/// entry is called from one that writes the coverage, keeping each line where it was.
	/// </summary>
	[TestMethod]
	public void DiscardsBecomeCoverage()
	{
		const string text = "#include \"sbox/pass.slangh\"\n#if ( PROGRAM == VFX_PROGRAM_PS )\n[shader( \"pixel\" )] float4 MainPs( float4 p : SV_Position, bool front : SV_IsFrontFace ) : SV_Target0\n{\n\tif ( p.x < 1 ) discard;\n\tclip( p.y - 1 );\n\treturn 1;\n}\n#endif\n";
		var form = GenericCombos.Transform( text, [], [], coverage: true );
		Assert.IsNotNull( form );
		var lines = form.Value.Text.Split( '\n' );
		var first = Array.IndexOf( lines, "#line 1" ) + 1;
		StringAssert.Contains( lines[first + 2], "float4 MainPsStandIn( float4 p : SV_Position, bool front : SV_IsFrontFace ) : SV_Target0", "the entry keeps its line" );
		StringAssert.Contains( lines[first + 4], "if ( p.x < 1 ) discard;" );
		StringAssert.Contains( form.Value.Text, "[shader( \"pixel\" )] float4 MainPs( float4 p : SV_Position, bool front : SV_IsFrontFace, out uint standInCoverage : SV_Coverage ) : SV_Target0" );
		StringAssert.Contains( form.Value.Text, "MainPsStandIn( p, front )" );
		Assert.IsNull( GenericCombos.Transform( text, [], [], coverage: false ), "nothing to read at run time and no coverage: the module itself" );
	}

	/// <summary>
	/// A branch on a combo read at run time becomes a block in a function: what it declares at its own level is declared
	/// before the block, and a branch ending in a dangling <c>else</c> keeps its combo keyed.
	/// </summary>
	[TestMethod]
	public void BranchDeclarationsAreHoisted()
	{
		const string text = "DynamicCombo( D_A, 0..1, Sys( ALL ) );\nDynamicCombo( D_B, 0..1, Sys( ALL ) );\nfloat4 Main( float x )\n{\n#if D_A\n\tfloat4 color = x;\n#else\n\tfloat4 color = 0;\n#endif\n#if D_B\n\tif ( x > 0 ) { x = 1; }\n\telse\n#endif\n\t{ x = 2; }\n\treturn color * x;\n}\n";
		var form = GenericCombos.Transform( text, ["D_A", "D_B"], [] );
		Assert.IsNotNull( form );
		CollectionAssert.AreEqual( new[] { "D_A" }, form.Value.Runtime.ToArray(), "D_B's branch ends in else" );
		var lines = form.Value.Text.Split( '\n' );
		var first = Array.IndexOf( lines, "#line 1" ) + 1;
		Assert.AreEqual( "float4 color; if ( bool( D_A ) ) {", lines[first + 4] );
		Assert.AreEqual( "\tcolor = x;", lines[first + 5] );
		Assert.AreEqual( "} else {", lines[first + 6] );
		Assert.AreEqual( "\tcolor = 0;", lines[first + 7] );
		Assert.AreEqual( "}", lines[first + 8] );
		Assert.AreEqual( "#if D_B", lines[first + 9] );
	}

	/// <summary>Every declaration on a line in a branch is hoisted, not just the first (Facepunch/sbox-public#12516).</summary>
	[TestMethod]
	public void DeclarationsSharingALineAreAllHoisted()
	{
		const string text = "DynamicCombo( D_A, 0..1, Sys( ALL ) );\nfloat4 Main( float x )\n{\n#if D_A\n\tfloat a; float2 b; a = x;\n#else\n\tfloat a; float2 b; a = 0;\n#endif\n\treturn a + b.x;\n}\n";
		var form = GenericCombos.Transform( text, ["D_A"], [] );
		Assert.IsNotNull( form );
		CollectionAssert.AreEqual( new[] { "D_A" }, form.Value.Runtime.ToArray() );
		var lines = form.Value.Text.Split( '\n' );
		var first = Array.IndexOf( lines, "#line 1" ) + 1;
		Assert.AreEqual( "float a; float2 b; if ( bool( D_A ) ) {", lines[first + 3] );
		Assert.AreEqual( "\ta = x;", lines[first + 4] );
		Assert.AreEqual( "\ta = 0;", lines[first + 6] );

		// A statement after an initializer would stay in the block: the combo stays keyed
		const string initialized = "DynamicCombo( D_A, 0..1, Sys( ALL ) );\nfloat4 Main( float x )\n{\n#if D_A\n\tfloat a = x; float2 b;\n#else\n\tfloat a = 0; float2 b;\n#endif\n\treturn a + b.x;\n}\n";
		form = GenericCombos.Transform( initialized, ["D_A"], [] );
		Assert.IsTrue( form is null || !form.Value.Runtime.Contains( "D_A" ) );
	}

	/// <summary>
	/// When the pixel entry sits inside a conditional branch (such as <c>#if ( D_QUAD_OVERDRAW ) ... #else MainPs #endif</c>),
	/// the coverage wrapper stays inside that same branch rather than being appended unconditionally after <c>#endif</c>, so
	/// compiling the other branch never sees a dangling call to <c>MainPsStandIn</c>.
	/// </summary>
	[TestMethod]
	public void CoverageWrapperStaysInsideConditionalBranch()
	{
		const string text = "#if ( D_QUAD_OVERDRAW )\n#include \"sbox/quad_overdraw.slangh\"\n#else\n[shader( \"pixel\" )] float4 MainPs( float4 p : SV_Position ) : SV_Target0\n{\n\t// } ignored in comment\n#if ( D_INNER )\n\tif ( p.x < 1 ) { discard; }\n#else\n\tif ( p.y < 1 ) { clip( p.y - 1 ); }\n#endif\n\treturn 1;\n}\n#endif\n";
		var form = GenericCombos.Transform( text, ["D_QUAD_OVERDRAW"], [], coverage: true );
		Assert.IsNotNull( form );
		Assert.AreEqual( 0, form.Value.Runtime.Count, "file-scope #if/#else keeps D_QUAD_OVERDRAW keyed" );

		var lines = form.Value.Text.Split( '\n' );
		var first = Array.IndexOf( lines, "#line 1" ) + 1;
		StringAssert.Contains( lines[first + 3], "float4 MainPsStandIn( float4 p : SV_Position ) : SV_Target0", "the entry keeps its line" );
		StringAssert.Contains( lines[first + 12], "[shader( \"pixel\" )] float4 MainPs( float4 p : SV_Position, out uint standInCoverage : SV_Coverage ) : SV_Target0", "wrapper follows the closing brace" );
		StringAssert.Contains( lines[first + 12], "MainPsStandIn( p )" );
		Assert.AreEqual( "#endif", lines[first + 13], "closing #endif keeps its line and stays after the wrapper" );

		// An entry whose body is split by an enclosing conditional cannot be wrapped safely
		const string split = "#if ( D_A )\n[shader( \"pixel\" )] float4 MainPs( float4 p : SV_Position ) : SV_Target0\n{\n\treturn 1;\n#endif\n}\n";
		Assert.IsNull( GenericCombos.Transform( split, [], [], coverage: true ) );
	}

	/// <summary>
	/// Shaders that swap <c>MainPs</c> for <c>sbox/quad_overdraw.slangh</c> under <c>#if ( D_QUAD_OVERDRAW )</c> compile their
	/// generic pixel stage cleanly for both <c>D_QUAD_OVERDRAW=0</c> and <c>D_QUAD_OVERDRAW=1</c>.
	/// </summary>
	[TestMethod]
	public void QuadOverdrawGenericFormsCompile()
	{
		foreach ( var (shader, extra) in new (string, Dictionary<string, int>)[]
		{
			("tools_shading_complexity.shader", new()),
			("sky.shader", new() { ["S_MODE_TOOLS_SHADING_COMPLEXITY"] = 1 }),
		} )
		{
			var (module, compiler) = Read( shader );
			var form = module.Generic( StageKind.Pixel );
			Assert.IsNotNull( form, $"{shader}: expected a generic pixel form" );

			foreach ( var quadOverdraw in new[] { 0, 1 } )
			{
				var values = module.Combos( StageKind.Pixel ).Where( c => !form.Value.Runtime.Contains( c.Name ) ).ToDictionary( c => c.Name, c => c.Min );
				foreach ( var (k, v) in extra ) values[k] = v;
				values["D_QUAD_OVERDRAW"] = quadOverdraw;

				var compiled = compiler.CompilePass( form.Value.Module, StageKind.Pixel, values ).Stage;
				Assert.IsTrue( compiled.Spirv.Length > 0, $"{shader} generic D_QUAD_OVERDRAW={quadOverdraw}" );
				Assert.AreEqual( 0, Scan( compiled.Spirv ).Kills, $"{shader} generic D_QUAD_OVERDRAW={quadOverdraw} has no kills" );
			}
		}
	}
}
