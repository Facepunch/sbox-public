using Borealis.Backend;
using Borealis.Content;
using Borealis.Shaders;
using Borealis.Slang;
using Borealis.Vulkan;
using System.IO;
using PackageCache = Borealis.Backend.LegacyShaderCache;

namespace BorealisVulkanTests;

[TestClass]
public class SamplerBindingTests
{
	static CompiledStage Compile( string text )
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault( r => File.Exists( Path.Combine( r, "shaders", "sbox", "pass.slangh" ) ) );
		if ( core is null ) Missing.Content( "No core shaders" );
		var native = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );
		if ( !File.Exists( Path.Combine( native, EngineFolders.Library( "slang" ) ) ) ) Missing.Content( "The engine's Slang isn't built" );
		var shaders = Path.Combine( core, "shaders" );
		var module = PassModule.FromText( Path.Combine( Path.GetTempPath(), "sampler_bindings.shader" ), text, [shaders] );
		var compiler = new SlangCompiler( native, [shaders] ) { UseOffline = false };
		return compiler.CompilePass( module, StageKind.Pixel, new Dictionary<string, int>() ).Stage;
	}

	[TestMethod]
	public void LegacyPackagesKeepValidBytecodeButRejectHiddenSamplerCollisions()
	{
		var stage = Compile( """
			SamplerState Late : register(s34);
			Texture2D image : register(t0);
			[shader("pixel")] float4 MainPs( float2 uv : TEXCOORD0 ) : SV_Target0 { return image.Sample( Late, uv ); }
			""" );
		var folder = Directory.CreateTempSubdirectory( "borealis-sampler-" );
		try
		{
			var module = PassModule.FromText( Path.Combine( folder.FullName, "test.shader" ), "" );
			var values = new Dictionary<string, int>();
			var key = PackageCache.Key( module, StageKind.Pixel, values, ShaderFile.AbiVersion );
			var sampler = stage.Bindings.Single( b => b.Kind == BindingKind.Sampler );
			var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>( stage.Spirv );
			for ( int i = 5; i < words.Length; i += (int)(words[i] >> 16) )
			{
				// OpDecorate Binding. Simulate the old compiler assigning the sampler a texture slot.
				if ( (words[i] & 0xffff) != 71 || words[i + 2] != 33 || words[i + 3] != sampler.Binding ) continue;
				words[i + 3] = (uint)ShaderAbi.Texture( 2 );
				var sparse = new CompiledStage
				{
					Stage = stage.Stage,
					Entry = stage.Entry,
					Spirv = stage.Spirv,
					Inputs = stage.Inputs,
					Bindings = stage.Bindings.Select( b => b == sampler ? b with { Binding = ShaderAbi.Texture( 2 ) } : b ).ToArray()
				};
				PackageCache.Save( folder.FullName, key, new CompiledPassStage { Stage = sparse } );
				Assert.IsNotNull( PackageCache.Load( folder.FullName, module, StageKind.Pixel, values, out _ ) );
				words[i + 3] = (uint)ShaderAbi.Texture( 0 );
				var old = new CompiledStage
				{
					Stage = stage.Stage,
					Entry = stage.Entry,
					Spirv = stage.Spirv,
					Inputs = stage.Inputs,
					Bindings = stage.Bindings.Where( b => b.Kind != BindingKind.Sampler ).ToArray()
				};
				PackageCache.Save( folder.FullName, key, new CompiledPassStage { Stage = old } );
				Assert.IsNull( PackageCache.Load( folder.FullName, module, StageKind.Pixel, values, out _ ) );
				return;
			}
			Assert.Fail( "No sampler binding decoration" );
		}
		finally
		{
			folder.Delete( recursive: true );
		}
	}

	[TestMethod]
	public void SparseSamplersKeepTheMaterialBuffer()
	{
		// s34 and t2 both lower to binding 48. Preserve s0 even though it's declared after the overflow.
		var stage = Compile( """
			SamplerState Late : register(s34);
			SamplerState First : register(s0);
			Texture2D image : register(t0);
			StructuredBuffer<float4> g_SurfaceMaterials : register(t2);
			[shader("pixel")] float4 MainPs( float2 uv : TEXCOORD0 ) : SV_Target0
			{
				return image.Sample( Late, uv ) + image.Sample( First, uv ) + g_SurfaceMaterials[0];
			}
			""" );

		Assert.AreEqual( ShaderAbi.Sampler( 0 ), stage.Bindings.Single( b => b.Variable == "First" ).Binding );
		var late = stage.Bindings.Single( b => b.Variable == "Late" );
		Assert.IsTrue( late.Binding > ShaderAbi.SamplerBase && late.Binding < ShaderAbi.TextureBase );
		Assert.AreEqual( ShaderAbi.Texture( 2 ), stage.Bindings.Single( b => b.Kind == BindingKind.MaterialRecords ).Binding );

		var bindings = SpirvReflection.Read( stage.Spirv ).Bindings;
		Assert.IsTrue( bindings.Any( b => b.Set == ShaderAbi.FragmentSet && b.Binding == late.Binding && b.Type == BindingType.Sampler ) );
		Assert.IsTrue( bindings.Any( b => b.Set == ShaderAbi.FragmentSet && b.Binding == ShaderAbi.Texture( 2 ) && b.Type == BindingType.StorageBuffer ) );
	}

	[TestMethod]
	public void IncompatibleAliasesFailCompilation()
	{
		var error = Assert.ThrowsException<ShaderCompileException>( () => Compile( """
			Texture2D image : register(t2);
			StructuredBuffer<float4> records : register(t2);
			[shader("pixel")] float4 MainPs() : SV_Target0
			{
				return image.Load( int3( 0, 0, 0 ) ) + records[0];
			}
			""" ) );
		StringAssert.Contains( error.Errors, "image" );
		StringAssert.Contains( error.Errors, "records" );
		StringAssert.Contains( error.Errors, $"binding {ShaderAbi.Texture( 2 )}" );
	}

	[TestMethod]
	public void TooManyLiveSamplersFailCompilation()
	{
		var count = ShaderAbi.TextureBase - ShaderAbi.SamplerBase + 1;
		var samplers = Enumerable.Range( 0, count ).Select( i => $"SamplerState S{i} : register(s{i});" );
		var reads = Enumerable.Range( 0, count ).Select( i => $"image.Sample( S{i}, uv )" );
		var error = Assert.ThrowsException<ShaderCompileException>( () => Compile( $$"""
			Texture2D image : register(t0);
			{{string.Join( "\n", samplers )}}
			[shader("pixel")] float4 MainPs( float2 uv : TEXCOORD0 ) : SV_Target0
			{
				return {{string.Join( " + ", reads )}};
			}
			""" ) );
		StringAssert.Contains( error.Errors, "sampler" );
		StringAssert.Contains( error.Errors, "MainPs" );
	}
}
