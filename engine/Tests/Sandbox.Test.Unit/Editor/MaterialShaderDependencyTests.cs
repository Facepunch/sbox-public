using Borealis.Slang;
using Editor;
using System;
using System.Collections.Generic;
using System.IO;

namespace EditorTests;

/// <summary>
/// A material's special dependency on what it reads of its shader (<see cref="SlangMaterialCompiler.ShaderFingerprint"/>): an
/// edit to the shader's code alone keeps it, while one to a header the shader includes that changes what the material reads
/// moves it, as does a header found in front of the one it read. A root whose path has the name's separator in it reads.
/// </summary>
[TestClass, DoNotParallelize]
public class MaterialShaderDependencyTests
{
	const string Module = """
		#include "lib/inputs.slangh"
		struct PS_INPUT { float4 vPositionPs : SV_Position; };
		[shader( "vertex" )] PS_INPUT MainVs( VS_INPUT i ) { PS_INPUT o; o.vPositionPs = float4( i.vPositionOs, 1 ); return o; }
		[shader( "pixel" )] float4 MainPs( PS_INPUT i ) : SV_Target0 { return 1; }
		""";

	// The vertex inputs, which a material reads for the model compiler (its VSInputSignature)
	static string Header( string uv ) => $"struct VS_INPUT {{ float3 vPositionOs : POSITION < Semantic( PosXyz ); >; float2 vUv : TEXCOORD0 < Semantic( {uv} ); >; }};\n";

	[TestMethod]
	public void WhatAMaterialReadsOfItsShaderAndHeaders()
	{
		var folder = Path.Combine( Path.GetTempPath(), $"material-dependency-{Guid.NewGuid():N}" );
		// The first root has no shaders folder yet: a creator's first override makes it
		var first = Path.Combine( folder, "first" );
		var second = Path.Combine( folder, "second" );
		Directory.CreateDirectory( first );
		Directory.CreateDirectory( Path.Combine( second, "shaders", "lib" ) );
		Directory.CreateDirectory( Path.Combine( second, "shaders", "test" ) );
		var check = SlangMaterialCompiler.SourcesCheckMs;
		SlangMaterialCompiler.SourcesCheckMs = 0;
		try
		{
			// In a folder of its own: its header is found in the roots' shaders, the first root's in front
			var module = Path.Combine( second, "shaders", "test", "dependency_test.shader" );
			File.WriteAllText( module, Module );
			File.WriteAllText( Path.Combine( second, "shaders", "lib", "inputs.slangh" ), Header( "LowPrecisionUv" ) );
			List<string> roots = [first, second];
			var features = new Dictionary<string, int>();

			var (name, fingerprint) = SlangMaterialCompiler.ShaderDependency( module, roots, features, out var sources );
			Assert.AreEqual( fingerprint, SlangMaterialCompiler.ShaderFingerprint( sources, name ), "unchanged" );

			// Code alone: the material reads the same
			File.WriteAllText( module, Module.Replace( "return 1;", "return 0.5;" ) );
			Assert.AreEqual( fingerprint, SlangMaterialCompiler.ShaderFingerprint( sources, name ), "a code edit keeps it" );

			// The header's vertex input: what it reads changes though the shader's own text doesn't
			File.WriteAllText( Path.Combine( second, "shaders", "lib", "inputs.slangh" ), Header( "LowPrecisionUv1" ) );
			var edited = SlangMaterialCompiler.ShaderFingerprint( sources, name );
			Assert.AreNotEqual( fingerprint, edited, "a header edit that changes what it reads moves it" );

			// A header found in front of the one it read, in the first root's shaders folder made only now
			(name, fingerprint) = SlangMaterialCompiler.ShaderDependency( module, roots, features, out sources );
			Assert.AreEqual( fingerprint, SlangMaterialCompiler.ShaderFingerprint( sources, name ) );
			Directory.CreateDirectory( Path.Combine( first, "shaders", "lib" ) );
			File.WriteAllText( Path.Combine( first, "shaders", "lib", "inputs.slangh" ), Header( "Uv" ) );
			Assert.AreNotEqual( fingerprint, SlangMaterialCompiler.ShaderFingerprint( sources, name ), "a header in front of it moves it" );
		}
		finally
		{
			SlangMaterialCompiler.SourcesCheckMs = check;
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A material's compiled file isn't adopted into a build (its edit info names its shader alone, not the headers its
	/// special dependency covers): the adopt job fails at once, so the build compiles it and records that dependency. Other
	/// sources are still adopted.
	/// </summary>
	[TestMethod]
	public void MaterialsAreCompiledRatherThanAdopted()
	{
		Assert.IsFalse( ContentCompilerHost.Adoptable( "/content/materials/rock.vmat" ) );
		Assert.IsFalse( ContentCompilerHost.Adoptable( "/content/materials/ROCK.VMAT" ) );
		Assert.IsTrue( ContentCompilerHost.Adoptable( "/content/textures/rock.vtex" ) );

		var folder = Path.Combine( Path.GetTempPath(), $"material-adopt-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( folder );
		try
		{
			var material = Path.Combine( folder, "rock.vmat" );
			File.WriteAllText( material, "" );
			Assert.IsFalse( ContentCompilerHost.RunJob( "adopt", material, null, folder, Path.Combine( folder, "report.txt" ), [] ), "not adopted" );
			Assert.IsFalse( File.Exists( Path.Combine( folder, "report.txt" ) ), "nothing ran" );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A root whose path has the name's separator in it (<c>|</c>, which Linux allows, never made here): its dependency's name
	/// keeps it as one part, and reads back to the same roots, so the recorded fingerprint answers.
	/// </summary>
	[TestMethod]
	public void ASeparatorInARootsPathReadsBack()
	{
		var folder = Path.Combine( Path.GetTempPath(), $"material-dependency-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( Path.Combine( folder, "shaders", "lib" ) );
		try
		{
			var module = Path.Combine( folder, "shaders", "dependency_test.shader" );
			File.WriteAllText( module, Module );
			File.WriteAllText( Path.Combine( folder, "shaders", "lib", "inputs.slangh" ), Header( "LowPrecisionUv" ) );
			List<string> roots = [Path.Combine( folder, "odd|root%7C" ), folder];

			var (name, fingerprint) = SlangMaterialCompiler.ShaderDependency( module, roots, new Dictionary<string, int>(), out var sources );
			Assert.AreEqual( 6, name.Split( '|' ).Length, $"each root one part ({name})" );
			Assert.AreEqual( fingerprint, SlangMaterialCompiler.ShaderFingerprint( sources, name ), "the same roots read back" );
			// Written before the version led the name: unknown, so the material compiles again
			Assert.IsNull( SlangMaterialCompiler.ShaderFingerprint( sources, name[(name.IndexOf( '|' ) + 1)..] ), "an unversioned name" );
			Assert.AreEqual( "odd|root%7C", Uri.UnescapeDataString( SlangMaterialCompiler.EscapeName( "odd|root%7C" ) ) );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A shader reading a legacy include native embeds, whose folder a Steam install ships empty: the include's embedded text
	/// is what its sources are checked by, so the material reads, and another embedded text moves it.
	/// </summary>
	[TestMethod]
	public void AnEmbeddedLegacyIncludeReadsWithoutItsFile()
	{
		var folder = Path.Combine( Path.GetTempPath(), $"material-dependency-{Guid.NewGuid():N}" );
		var shaders = Path.Combine( folder, "shaders" );
		Directory.CreateDirectory( Path.Combine( shaders, "sbox" ) );
		Directory.CreateDirectory( Path.Combine( shaders, LegacyShaders.Folder ) );
		// The file that marks the engine's shaders folder, whose legacy folder is the embedded set
		File.WriteAllText( Path.Combine( shaders, "sbox", "pass.slangh" ), "" );
		var module = Path.Combine( shaders, "dependency_test.shader" );
		File.WriteAllText( module, Module.Replace( "lib/inputs.slangh", "legacy/common/features.hlsl" ) );
		var embedded = LegacyShaders.Embedded;
		var check = SlangMaterialCompiler.SourcesCheckMs;
		SlangMaterialCompiler.SourcesCheckMs = 0;
		try
		{
			LegacyShaders.Embedded = n => n == "common/features.hlsl" ? Header( "LowPrecisionUv" ) : null;
			var (name, fingerprint) = SlangMaterialCompiler.ShaderDependency( module, [folder], new Dictionary<string, int>(), out var sources );
			Assert.AreEqual( fingerprint, SlangMaterialCompiler.ShaderFingerprint( sources, name ), "unchanged" );

			LegacyShaders.Embedded = n => n == "common/features.hlsl" ? Header( "LowPrecisionUv1" ) : null;
			Assert.AreNotEqual( fingerprint, SlangMaterialCompiler.ShaderFingerprint( sources, name ), "another embedded text moves it" );
		}
		finally
		{
			LegacyShaders.Embedded = embedded;
			SlangMaterialCompiler.SourcesCheckMs = check;
			Directory.Delete( folder, true );
		}
	}
}
