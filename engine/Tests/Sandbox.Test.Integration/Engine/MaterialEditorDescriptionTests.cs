using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NativeEngine;
using Sandbox.ShaderCompiler;

namespace EngineTests;

/// <summary>
/// The material editor reads a shader only a Slang module describes from the module's MATERIAL_INPUTS block
/// (MaterialEditorDescription, through IAssetSystem::DescribeModuleShader). The reference is what each surface's VFX .shader
/// compiled to before it was Slang, frozen in Data/MaterialDescriptions: the same features and rules, and in every feature
/// state checked (each feature's values alone, and every pair) the same UI variables with the same types, UI, groups,
/// defaults, ranges and texture inputs, and the same literal attributes.
/// </summary>
[TestClass]
public class MaterialEditorDescriptionTests
{
	static string Game => Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" );

	/// <summary>
	/// Attributes only Borealis reads, which modules declare and no .shader ever did (AnimatesVertices keeps foliage and fur
	/// out of static shadow caches).
	/// </summary>
	static readonly string[] ModuleOnlyAttributes = ["AnimatesVertices"];

	[TestMethod]
	[DataRow( "core/shaders/skin" )]
	[DataRow( "core/shaders/blendable" )]
	[DataRow( "core/shaders/foliage" )]
	[DataRow( "core/shaders/fur" )]
	[DataRow( "core/shaders/vertex_color" )]
	[DataRow( "core/shaders/static_overlay" )]
	[DataRow( "core/shaders/water_simple" )]
	[DataRow( "core/shaders/terrain_preview" )]
	[DataRow( "core/shaders/glass" )]
	[DataRow( "core/shaders/eyeball" )]
	[DataRow( "core/shaders/terrain" )]
	[DataRow( "core/shaders/water" )]
	[DataRow( "core/shaders/sky" )]
	[DataRow( "core/shaders/unlit" )]
	[DataRow( "core/shaders/line" )]
	[DataRow( "addons/citizen/Assets/shaders/citizen_eye" )]
	public void ModulesDescribeTheirMaterialsAsTheirShaders( string shaderPath )
	{
		Check( shaderPath + ".shader", shaderPath, [], [], shaderPath.EndsWith( "citizen_eye" ) ? CitizenEyeControls : [] );
	}

	/// <summary>The procedural eye's artist controls, fields of its surface that citizen_eye.shader never had.</summary>
	static readonly string[] CitizenEyeControls = ["g_vIrisColor", "g_flDetailSeed", "g_flPupilSize", "g_flIrisRadius", "g_vIrisCenter"];

	/// <summary>
	/// standard.shader describes the materials of complex, simple and generic, which stand for it (ShaderAliases), with
	/// complex's inputs: complex.shader's description is the reference, less the features the standard surface doesn't do
	/// and what only they use.
	/// </summary>
	[TestMethod]
	public void StandardDescribesComplexMaterialsLessWhatItDoesNotDo()
	{
		Check( "core/shaders/standard.shader", "core/shaders/complex",
			["F_ANISOTROPIC_GLOSS", "F_RETRO_REFLECTIVE", "F_ENABLE_NORMAL_SELF_SHADOW", "F_USE_BENT_NORMALS", "F_SECONDARY_UV", "F_DIFFUSE_WRAP", "F_CLOTH_SHADING", "F_PARALLAX_OCCLUSION"],
			["g_flLightRangeForSelfShadowNormals"], [] );
	}

	/// <summary>
	/// The module at <paramref name="modulePath"/> described as the snapshot of the shader at <paramref name="referencePath"/>
	/// says, less <paramref name="notOffered"/> features (their rules too) and <paramref name="notOfferedVariables"/>, plus
	/// <paramref name="moduleOnlyVariables"/>. Paths are relative to the game folder.
	/// </summary>
	static void Check( string modulePath, string referencePath, string[] notOffered, string[] notOfferedVariables, string[] moduleOnlyVariables )
	{
		var name = Path.GetFileName( referencePath );
		var moduleFile = Path.Combine( Game, modulePath );
		if ( !File.Exists( moduleFile ) ) Missing.Content( $"No {modulePath}" );
		var module = PassModule.Read( moduleFile, [Path.GetDirectoryName( moduleFile ), Path.Combine( Game, "core", "shaders" )] );
		bool Offered( string line ) => !notOffered.Any( f => line.Split( '\t', ' ', '=' ).Contains( f ) ) && !notOfferedVariables.Any( v => line.Split( '\t' )[0] == v );

		var snapshot = Snapshot.Read( SnapshotFile( name ) );

		// Features and rules: the module's FEATURES lines, read as the editor reads them
		var reference = snapshot[""];
		var featureLines = MaterialEditorDescription.Describe( module, new Dictionary<string, int>() ).Split( '\n' ).First( l => l.StartsWith( "featurelines\t" ) )["featurelines\t".Length..].Replace( "\\n", "\n" );
		var features = Records( MaterialEditorDescription.DescribeFeatures( featureLines ) );
		CollectionAssert.AreEquivalent( Lines( reference, "feature" ).Where( Offered ).ToList(), Lines( features, "feature" ), "features" );
		CollectionAssert.AreEquivalent( Lines( reference, "rule" ).Where( Offered ).ToList(), Lines( features, "rule" ), "rules" );

		var mismatches = new List<string>();
		foreach ( var state in States( features ) )
		{
			if ( !snapshot.TryGetValue( Snapshot.Key( state ), out var expected ) )
			{
				mismatches.Add( $"[{state}] not in the snapshot: the module offers a feature state {name}.shader didn't" );
				continue;
			}

			var actual = Records( MaterialEditorDescription.Describe( module, MaterialEditorDescription.ParseFeatureValues( state ) ) );
			foreach ( var kind in new[] { "variable", "attribute" } )
			{
				var e = Lines( expected, kind ).Where( Offered ).ToList();
				var a = Lines( actual, kind ).Where( l => !(kind == "attribute" ? ModuleOnlyAttributes : moduleOnlyVariables).Contains( l.Split( '\t' )[0] ) ).ToList();
				foreach ( var missing in e.Except( a ) ) mismatches.Add( $"[{state}] {kind} the module lacks or differs: {missing}" );
				foreach ( var extra in a.Except( e ) ) mismatches.Add( $"[{state}] {kind} only the module has: {extra}" );
			}
		}

		Assert.AreEqual( 0, mismatches.Count, string.Join( "\n", mismatches.Distinct().Take( 60 ) ) );
	}

	/// <summary>
	/// The snapshot of <paramref name="name"/>.shader beside the test assembly (checked in under engine/Tests). Nothing
	/// compiles with vfx any more, so they're frozen: a change the reference should follow is made in the file by hand.
	/// </summary>
	static string SnapshotFile( string name ) => Path.Combine( AppContext.BaseDirectory, "Data", "MaterialDescriptions", name + ".txt" );

	/// <summary>
	/// A vfx compile's description in every feature state the test asks about, as text. The no-features state ("") holds the
	/// features, rules, variables and attributes; every other state only the variable and attribute records it adds
	/// (<c>+</c>) to or drops (<c>-</c>) from the no-features state's, so the files stay small.
	/// </summary>
	static class Snapshot
	{
		public static Dictionary<string, List<string[]>> Read( string path )
		{
			if ( !File.Exists( path ) ) Assert.Fail( $"No snapshot at {path}" );
			var states = new Dictionary<string, List<string>>( StringComparer.Ordinal );
			List<string> lines = null;
			foreach ( var raw in File.ReadAllLines( path ) )
			{
				if ( raw.Length == 0 || raw[0] == '#' ) continue;
				if ( raw == "==" || raw.StartsWith( "== ", StringComparison.Ordinal ) )
				{
					var state = raw.Length > 3 ? raw[3..] : "";
					lines = state.Length == 0 ? [] : [.. states[""].Where( IsValue )];
					states[Key( state )] = lines;
				}
				else if ( raw[0] == '+' ) lines.Add( raw[1..] );
				else if ( raw[0] == '-' ) lines.Remove( raw[1..] );
				else lines.Add( raw );
			}

			if ( !states.ContainsKey( "" ) ) Assert.Fail( $"{path} has no no-features state" );
			return states.ToDictionary( s => s.Key, s => Records( string.Join( "\n", s.Value ) ), StringComparer.Ordinal );
		}

		/// <summary>A state's features in one order, so a module that lists its features in another finds the same state.</summary>
		public static string Key( string state ) => string.Join( " ", state.Split( ' ', StringSplitOptions.RemoveEmptyEntries ).Order( StringComparer.Ordinal ) );

		/// <summary>A variable or attribute record, which changes with the feature state.</summary>
		static bool IsValue( string line ) => line.StartsWith( "variable\t", StringComparison.Ordinal ) || line.StartsWith( "attribute\t", StringComparison.Ordinal );
	}

	/// <summary>Each feature's values alone and every pair of features, from the module's features (the reference's, less those not offered).</summary>
	static IEnumerable<string> States( List<string[]> reference )
	{
		// Not pairs an Allow1 rule forbids: the editor applies rules before it asks, as the CVfx does inside
		var exclusive = reference.Where( r => r[0] == "rule" && r[1].StartsWith( "Allow1 ", StringComparison.Ordinal ) )
			.Select( r => r[1].Split( ' ' ).Skip( 1 ).Select( t => t.Split( '=' )[0] ).ToHashSet() ).ToList();
		bool Allowed( string a, string b ) => !exclusive.Any( g => g.Contains( a.Split( '=' )[0] ) && g.Contains( b.Split( '=' )[0] ) );

		var singles = new List<string>();
		foreach ( var f in reference.Where( r => r[0] == "feature" ) )
		{
			int min = int.Parse( Value( f, "min" ) ), max = int.Parse( Value( f, "max" ) );
			for ( int v = min + 1; v <= max; v++ ) singles.Add( $"{f[1]}={v}" );
		}

		yield return "";
		foreach ( var s in singles ) yield return s;
		for ( int i = 0; i < singles.Count; i++ )
			for ( int j = i + 1; j < singles.Count; j++ )
				if ( singles[i].Split( '=' )[0] != singles[j].Split( '=' )[0] && Allowed( singles[i], singles[j] ) ) yield return singles[i] + " " + singles[j];
	}

	static List<string[]> Records( string text ) => [.. text.Split( '\n', StringSplitOptions.RemoveEmptyEntries ).Select( l => l.TrimEnd( '\r' ).Split( '\t' ) )];

	static string Value( string[] record, string key ) => record.Skip( 2 ).FirstOrDefault( f => f.StartsWith( key + "=", StringComparison.Ordinal ) )?[(key.Length + 1)..] ?? "";

	/// <summary>A kind's records as comparable lines: name, then the fields in order, numbers normalised.</summary>
	static List<string> Lines( List<string[]> records, string kind ) => [.. records.Where( r => r[0] == kind ).Select( r => string.Join( "\t", r.Skip( 1 ).Select( Normalise ) ) )];

	static string Normalise( string field )
	{
		var eq = field.IndexOf( '=' );
		if ( eq < 0 ) return field;
		var parts = field[(eq + 1)..].Split( ' ' );
		if ( parts.Length == 0 || !parts.All( p => float.TryParse( p, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _ ) ) ) return field;
		return field[..(eq + 1)] + string.Join( " ", parts.Select( p => float.Parse( p, System.Globalization.CultureInfo.InvariantCulture ).ToString( "0.#####", System.Globalization.CultureInfo.InvariantCulture ) ) );
	}
}
