using Sandbox.ShaderCompiler;
using System.IO;

namespace BorealisVulkanTests;

/// <summary>
/// The one conversion result the device, the shader corpus and the editor's upgrade give (<see cref="ConversionReport"/>):
/// dropped stages and stood-in includes read from the module's notes, includes resolved where the compiler finds them.
/// </summary>
[TestClass]
public class ConversionReportTests
{
	[TestMethod]
	public void ReportListsDroppedStagesStandInsAndIncludes()
	{
		var folder = Directory.CreateTempSubdirectory( "conversion-report" ).FullName;
		try
		{
			File.WriteAllText( Path.Combine( folder, "found.hlsl" ), "// found\n" );
			var programs = new Dictionary<string, string>
			{
				["VFX_PROGRAM_VS"] = "#include \"found.hlsl\"\nfloat4 MainVs() : SV_Position { return 0; }\n",
				["VFX_PROGRAM_GS"] = "",
				["VFX_PROGRAM_PS"] = "#include \"environmentsystems/shaders/tonemap_exempt.hlsl\"\n#include \"nowhere/missing.hlsl\"\nfloat4 MainPs() : SV_Target0 { return 1; }\n",
			};
			var module = PassConverter.FromEmbedded( programs, [], "report_test" );
			var report = ConversionReport.Of( "report_test.shader_c", ConversionSource.Embedded, module, [folder] );

			CollectionAssert.AreEqual( new[] { "GS" }, report.DroppedStages.ToArray() );
			CollectionAssert.AreEqual( new[] { "environmentsystems/shaders/tonemap_exempt.hlsl" }, report.StoodIn.ToArray() );
			Assert.AreEqual( Path.GetFullPath( Path.Combine( folder, "found.hlsl" ) ), report.Includes.Single( i => i.Include == "found.hlsl" ).Path );
			Assert.IsNull( report.Includes.Single( i => i.Include == "nowhere/missing.hlsl" ).Path );
			var line = report.ToString();
			StringAssert.Contains( line, "nowhere/missing.hlsl isn't found" );
			StringAssert.Contains( line, "geometry stage" );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}
	/// <summary>
	/// A package's vertex and pixel programs refused a GPU-driven form at conversion (a <c>MainVs</c> taking <c>SV_ViewID</c>)
	/// say why in the conversion report, which a creator reads: refused there, no GPU-driven compile is tried to explain it.
	/// </summary>
	[TestMethod]
	public void ReportSaysWhyThereIsNoGpuDrivenForm()
	{
		var programs = new Dictionary<string, string>
		{
			["VFX_PROGRAM_VS"] = "float4 MainVs( uint nView : SV_ViewID ) : SV_Position { return float4( nView, 0, 0, 1 ); }\n",
			["VFX_PROGRAM_PS"] = "float4 MainPs() : SV_Target0 { return 1; }\n",
		};
		var module = PassConverter.FromEmbedded( programs, [], "view_id_test" );
		Assert.IsFalse( EmbeddedGpuDriven.Generates( module ) );
		var report = ConversionReport.Of( "view_id_test.shader_c", ConversionSource.Embedded, module, [] );
		StringAssert.Contains( report.GpuDrivenRefused, "system value" );
		StringAssert.Contains( report.ToString(), "no GPU-driven form: its MainVs reads a system value" );

		// A module that has one says nothing of it
		var plain = PassConverter.FromEmbedded( new Dictionary<string, string> { ["VFX_PROGRAM_VS"] = "float4 MainVs( float3 v : POSITION ) : SV_Position { return float4( v, 1 ); }\n", ["VFX_PROGRAM_PS"] = programs["VFX_PROGRAM_PS"] }, [], "plain_test" );
		Assert.IsNull( ConversionReport.Of( "plain_test.shader_c", ConversionSource.Embedded, plain, [] ).GpuDrivenRefused );
	}
}

