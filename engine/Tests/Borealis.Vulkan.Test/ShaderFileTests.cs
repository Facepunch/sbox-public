using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Content;
using Borealis.Shaders;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace BorealisVulkanTests;

/// <summary>
/// Reading compiled vfx shaders (<c>.shader_c</c>): the test project's own (<see cref="Fixtures.CompiledShaderRoot"/>) and
/// the checkout's content, which build-shaders compiles. Inconclusive where they haven't been built.
/// </summary>
[TestClass]
public class ShaderFileTests
{
	/// <summary>The game's content behind the test project's compiled shaders (<see cref="Fixtures.WithCompiledShaders"/>).</summary>
	internal static ContentFiles Files => Fixtures.WithCompiledShaders();

	/// <summary>
	/// A stream a mesh lacks reads the default stream: a texture coordinate (a vertex paint tint, TEXCOORD5) reads zeros, so
	/// a shader that takes alpha 0 as "not painted" draws a mesh without vertex paint as it is; anything else reads
	/// (0, 0, 0, 1). Streams the mesh has are its own.
	/// </summary>
	[TestMethod]
	public void MissingTexCoordsReadZeros()
	{
		VertexInput[] inputs =
		[
			new( 0, VertexSemantic.Position, 0, SpirvScalar.Float, 3 ),
			new( 1, VertexSemantic.TexCoord, 5, SpirvScalar.Float, 4 ),
			new( 2, VertexSemantic.Color, 0, SpirvScalar.Float, 4 ),
			new( 3, VertexSemantic.TexCoord, 4, SpirvScalar.UInt, 4 ),
		];
		var attributes = ShaderDefaults.MapVertices( inputs, input => input.Semantic == VertexSemantic.Position ? new VertexAttribute( 0, 0, VertexFormat.Float3, 0 ) : null, defaultBuffer: 2 );

		Assert.AreEqual( new VertexAttribute( 0, 0, VertexFormat.Float3, 0 ), attributes[0] );
		Assert.AreEqual( new VertexAttribute( 1, 2, VertexFormat.Float4, ShaderDefaults.ZeroDefaultOffset ), attributes[1] );
		Assert.AreEqual( new VertexAttribute( 2, 2, VertexFormat.Float4, 0 ), attributes[2] );
		Assert.AreEqual( new VertexAttribute( 3, 2, VertexFormat.UInt4, ShaderDefaults.ZeroDefaultOffset ), attributes[3] );
	}

	/// <summary>
	/// Every combo of a compiled shader (line, a copy of the engine's old .shader kept by the tests) decompresses to valid SPIR-V
	/// that reflects, and the vertex shader reads the position by semantic.
	/// </summary>
	[TestMethod]
	public void CompiledCombosRead()
	{
		var shader = Borealis.Source2.Shaders.Source2ShaderReader.Read( Files.Read( "shaders/line.shader" ), "line" );
		CollectionAssert.AreEqual( new[] { "Forward", "Depth" }, shader.Modes.Select( m => m.Name ).ToArray() );

		foreach ( var type in new[] { ShaderProgramType.Vertex, ShaderProgramType.Pixel } )
		{
			var program = shader[type];
			Assert.IsTrue( program.ComboCount > 0 );
			foreach ( var id in program.ComboIds.ToArray() )
			{
				foreach ( var module in program.LoadCombo( id ).Shaders.Where( s => s is not null ) )
				{
					Assert.AreEqual( 0x07230203u, BitConverter.ToUInt32( module.Spirv ) );
					SpirvReflection.Read( module.Spirv );
				}
			}
		}

		var vertex = shader[ShaderProgramType.Vertex].LoadCombo( 0 ).Dynamic( 0 ).Shader;
		var semantics = vertex.AttributeMap.Select( s => ((VertexSemantic)(s >> 4), s & 15) ).ToArray();
		CollectionAssert.Contains( semantics, (VertexSemantic.Position, 0) );
		Assert.AreEqual( "MainVs", vertex.EntryPoint( ShaderProgramType.Vertex ) );
	}

	/// <summary>
	/// An older compiler's file has eight (offset, size) pairs before its programs, not nine (2023's package shaders:
	/// fresnel_glow, mtoon, shieldglow): the same file laid out that way reads the same modes and programs.
	/// </summary>
	[TestMethod]
	public void EightProgramHeaderReads()
	{
		var bytes = Files.Read( "shaders/line.shader" );
		var shader = Borealis.Source2.Shaders.Source2ShaderReader.Read( bytes, "line" );
		var older = Borealis.Source2.Shaders.Source2ShaderReader.Read( WithEightPrograms( bytes ), "line" );
		CollectionAssert.AreEqual( shader.Modes.Select( m => m.Name ).ToArray(), older.Modes.Select( m => m.Name ).ToArray() );
		for ( int type = 0; type < 9; type++ )
		{
			Assert.AreEqual( shader.Programs[type]?.ComboCount, older.Programs[type]?.ComboCount, $"program {(ShaderProgramType)type}" );
		}

		var vertex = older[ShaderProgramType.Vertex];
		Assert.AreEqual( 0x07230203u, BitConverter.ToUInt32( vertex.LoadCombo( vertex.ComboIds[0] ).Shaders.First( s => s is not null ).Spirv ) );
	}

	/// <summary>
	/// A compiled file with its programs' header as an older compiler wrote it: eight pairs, the ninth (no program) taken out
	/// and everything after it eight bytes earlier.
	/// </summary>
	static byte[] WithEightPrograms( byte[] data )
	{
		// The resource header: size, versions, then the block table's offset (from its own field) and count; 12 bytes a block
		var table = 8 + BitConverter.ToInt32( data, 8 );
		var count = BitConverter.ToInt32( data, 12 );
		int Offset( int i ) => table + i * 12 + 4 + BitConverter.ToInt32( data, table + i * 12 + 4 );
		var block = -1;
		for ( int i = 0; i < count; i++ )
		{
			var name = System.Text.Encoding.ASCII.GetString( data, table + i * 12, 4 );
			if ( (name == "SPRV" || name == "DATA") && BitConverter.ToInt32( data, table + i * 12 + 8 ) > 0 ) block = i;
		}

		var start = Offset( block );
		Assert.AreEqual( 72, BitConverter.ToInt32( data, start ), "nine pairs before the first program" );
		Assert.AreEqual( 0L, BitConverter.ToInt64( data, start + 64 ), "no ninth program" );

		var result = new List<byte>( data.AsSpan( 0, start + 64 ).ToArray() );
		result.AddRange( data.AsSpan( start + 72 ).ToArray() );
		var bytes = result.ToArray();
		for ( int p = 0; p < 8; p++ )
		{
			var at = start + p * 8;
			if ( BitConverter.ToInt32( bytes, at ) != 0 ) BitConverter.TryWriteBytes( bytes.AsSpan( at ), BitConverter.ToInt32( bytes, at ) - 8 );
		}

		// The block is eight bytes shorter, and the blocks after it start eight bytes earlier
		for ( int i = 0; i < count; i++ )
		{
			var field = table + i * 12;
			if ( i == block ) BitConverter.TryWriteBytes( bytes.AsSpan( field + 8 ), BitConverter.ToInt32( bytes, field + 8 ) - 8 );
			else if ( Offset( i ) > start ) BitConverter.TryWriteBytes( bytes.AsSpan( field + 4 ), BitConverter.ToInt32( bytes, field + 4 ) - 8 );
		}

		return bytes;
	}

	/// <summary>
	/// A lit .shader (surface_test_rock, lit by ShadingModelStandard as material shaders are): its modes and features, the
	/// constant buffer layouts it was compiled against, and every pixel shader combo read and reflected.
	/// </summary>
	[TestMethod]
	public void LitShaderCombosRead()
	{
		var shader = Borealis.Source2.Shaders.Source2ShaderReader.Read( Files.Read( "shaders/surface_test_rock.shader" ), "surface_test_rock" );
		CollectionAssert.AreEqual( new[] { "Forward", "Depth" }, shader.Modes.Select( m => m.Name ).ToArray() );
		Assert.AreEqual( ("S_MODE_DEPTH", 1), shader.Mode( "Depth" ).Settings.Single() );
		Assert.IsTrue( shader.FeatureIndex( "F_RENDER_BACKFACES" ) >= 0 );

		// The layouts Borealis's mirrors must match
		var pixel = shader[ShaderProgramType.Pixel];
		Assert.AreEqual( 1088, pixel.ConstantBuffers.Single( c => c.Name == "PerViewConstantBuffer_t" ).Size );

		// The view's environment: each block where ShaderAbi.ViewEnvironmentBlocks puts it, as the renderers fill it
		var environment = pixel.ConstantBuffers.Single( c => c.Name == ShaderAbi.ViewEnvironment );
		// This checked-in shader predates DistantShadowCB. Its last register must still be the lookup indices.
		Assert.AreEqual( ShaderAbi.ViewEnvironmentLookupsOffset + 16, environment.Size );
		Assert.AreEqual( ShaderAbi.ViewEnvironmentLookupsOffset, environment.Members.Single( m => m.Name == "g_vViewLookupIndices" ).Offset );
		var firstMembers = new[] { "g_bFogTypeEnabled", "NumLights", "g_DirectionalLightColor", "ClusterCounts", "FogControl" };
		for ( int i = 0; i < firstMembers.Length; i++ )
			Assert.AreEqual( ShaderAbi.ViewEnvironmentBlocks[i].Offset, environment.Members.Single( m => m.Name == firstMembers[i] ).Offset, firstMembers[i] );

		Assert.IsTrue( ReadPixelCombos( pixel ) > 0 );
	}

	/// <summary>
	/// What the material editor shows of a variable, which <c>Shader.Schema</c> gives code: its group, widget, range and an
	/// input texture's file ending, read from where vfx wrote them.
	/// </summary>
	[TestMethod]
	public void MaterialEditorFieldsRead()
	{
		var shader = Borealis.Source2.Shaders.Source2ShaderReader.Read( Files.Read( "shaders/surface_test_rock.shader" ), "surface_test_rock" );
		var variables = shader.Features.Variables;

		var color = variables.Single( v => v.Name == "TextureColor" );
		Assert.AreEqual( "color", color.TextureEnding ); // vfx keeps the source's "_color" without its underscore
		Assert.AreEqual( "Color,10/10", color.UiGroup );

		var tint = variables.Single( v => v.Name == "g_vTint" );
		Assert.AreEqual( 2, tint.UiType ); // a colour
		Assert.AreEqual( "Color,10/40", tint.UiGroup );

		var roughness = variables.Single( v => v.Name == "g_flRoughnessScale" );
		Assert.AreEqual( 0f, roughness.FloatMin[0] );
		Assert.AreEqual( 2f, roughness.FloatMax[0] );
		Assert.AreEqual( 1f, roughness.FloatDefault[0] );
		Assert.AreEqual( "Roughness,10/50", roughness.UiGroup );
	}

	/// <summary>Every pixel shader combo of a program read, and each distinct module reflected.</summary>
	static int ReadPixelCombos( ShaderProgram pixel )
	{
		var timer = Stopwatch.StartNew();
		var modules = 0;
		var specialized = 0;
		var reflected = new HashSet<byte[]>( ReferenceEqualityComparer.Instance );
		foreach ( var id in pixel.ComboIds.ToArray() )
		{
			foreach ( var module in pixel.LoadCombo( id ).Shaders.Where( s => s is not null ) )
			{
				modules++;
				if ( module.Constants.Length > 0 ) specialized++;
				if ( reflected.Add( module.Shared.Spirv ) ) SpirvReflection.Read( module.Spirv );
			}
		}

		Console.WriteLine( $"{pixel.ComboCount} pixel combos, {modules} shaders ({specialized} specialized, {reflected.Count} distinct modules) in {timer.ElapsedMilliseconds} ms" );
		return modules;
	}

	/// <summary>
	/// A compiled material's KV3: its shader, features and parameters, and the compiled textures it names, mips
	/// (LZ4 or Zstandard compressed, or raw) all present.
	/// </summary>
	[TestMethod]
	public void MaterialAndTexturesRead()
	{
		var files = Files;
		var path = files.Find( "materials/default/white.vmat" ) ?? files.Find( "materials/default.vmat" );
		if ( path is null ) Missing.Content( "No compiled core materials" );

		var material = Borealis.Source2.Materials.MaterialFile.Load( path );
		Assert.AreEqual( "shaders/standard.shader", material.Shader );
		Assert.IsTrue( material.Textures.ContainsKey( "g_tColor" ) );
		Assert.AreEqual( 4, material.Value( "g_vColorTint" ).Length );

		foreach ( var texture in material.Textures.Values )
		{
			var file = files.Find( texture );
			if ( file is null ) continue;
			var vtex = Borealis.Source2.Materials.TextureFile.Load( file );
			Assert.AreNotEqual( Format.Unknown, vtex.Format, texture );
			for ( int mip = 0; mip < vtex.Mips; mip++ )
			{
				var w = Math.Max( vtex.Width >> mip, 1 );
				var h = Math.Max( vtex.Height >> mip, 1 );
				Assert.AreEqual( vtex.Format.RowPitch( w ) * vtex.Format.Rows( h ) * vtex.Slices, vtex.MipData[mip].Length, $"{texture} mip {mip}" );
			}
		}
	}

	/// <summary>
	/// Combo ids follow the material system: a mode sets its combo (sky's ToolsShadingComplexity,
	/// S_MODE_TOOLS_SHADING_COMPLEXITY), a feature sets its static combo (F_TEXTURE_FORMAT2, S_TEXTURE_FORMAT), and every
	/// chosen combo was compiled.
	/// </summary>
	[TestMethod]
	public void ComboIdsFollowModeAndFeatures()
	{
		var shader = Borealis.Source2.Shaders.Source2ShaderReader.Read( Files.Read( "shaders/sky.shader" ), "sky" );
		var pixel = shader[ShaderProgramType.Pixel];
		var features = new int[shader.Features.StaticCombos.Length];

		var forward = shader.StaticComboId( pixel, shader.Mode( "Forward" ), features );
		var complexity = shader.StaticComboId( pixel, shader.Mode( "ToolsShadingComplexity" ), features );
		var modeComplexity = pixel.StaticCombos.Single( c => c.Name == "S_MODE_TOOLS_SHADING_COMPLEXITY" );
		Assert.AreEqual( forward + modeComplexity.Stride, complexity );

		features[shader.FeatureIndex( "F_TEXTURE_FORMAT2" )] = 1;
		var format = shader.StaticComboId( pixel, shader.Mode( "Forward" ), features );
		Assert.AreEqual( forward + pixel.StaticCombos.Single( c => c.Name == "S_TEXTURE_FORMAT" ).Stride, format );

		Assert.IsTrue( pixel.HasCombo( forward ) && pixel.HasCombo( complexity ) && pixel.HasCombo( format ) );
	}
}

/// <summary>
/// Drawing with s&amp;box's compiled shaders on Borealis.Vulkan, offscreen with validation: pipelines, layouts and bindings all
/// come from the <c>.shader_c</c>.
/// </summary>
[TestClass]
[DoNotParallelize]
public class ShaderDrawTests : GpuTest
{
	const int Size = 64;

	[StructLayout( LayoutKind.Sequential )]
	struct Vertex
	{
		public Vector3 Position;
		public Vector2 Uv;
		public Vector4 Normal;
		public Vector4 Tangent;
	}

	/// <summary>
	/// A matrix attribute nothing sets is identity, as on Source 2: a HUD line's draws don't set its TransformMat, and with
	/// zeros its quad has no position.
	/// </summary>
	[TestMethod]
	public void UnsetMatrixAttributesAreIdentity()
	{
		// The HUD line is a module alone: a library with modules on describes it
		using var backend = new Borealis.Backend.BackendDevice( Device );
		var library = backend.Shaders;
		var shader = library.Load( "shaders/ui/hud/line.shader" );
		Assert.IsNotNull( shader, "the HUD line's module" );
		var stage = library.Variant( shader, "Forward", new int[shader.Features.StaticCombos.Length] ).Vertex;
		var data = new byte[stage.MaterialBuffer.Size];
		stage.WriteMaterialConstants( data );

		var found = 0;
		foreach ( var (variable, offset) in stage.MaterialConstants )
		{
			if ( variable.Attribute is not ("LayerMat" or "TransformMat") ) continue;
			for ( int i = 0; i < 16; i++ ) Assert.AreEqual( i % 5 == 0 ? 1f : 0f, BitConverter.ToSingle( data, offset + i * 4 ), $"{variable.Attribute}[{i}]" );
			found++;
		}

		Assert.AreEqual( 1, found, "TransformMat in the HUD line's vertex constants" );
	}

	/// <summary>
	/// A lit .shader's Forward mode (surface_test_rock's, with its specialization constants and the material constant buffer
	/// filled from the shader's defaults) colours a quad, and its Depth mode draws depth, both through layouts reflected from
	/// the SPIR-V.
	/// </summary>
	[TestMethod]
	public void LitShaderDrawsForwardAndDepth()
	{
		using var library = new Borealis.Shaders.ShaderLibrary( Device, ShaderFileTests.Files, Borealis.Source2.Shaders.Source2ShaderReader.Instance );
		using var defaults = new ShaderDefaults( Device );
		var shader = library.Load( "shaders/surface_test_rock.shader" );
		var features = new int[shader.Features.StaticCombos.Length];

		var forward = library.Variant( shader, "Forward", features );
		Assert.IsNotNull( forward.Pixel.Bytecode );
		Assert.IsTrue( forward.Resources.Any( r => r.Kind == ShaderResourceKind.MaterialConstants && r.Set == ShaderAbi.FragmentSet ) );
		Assert.IsTrue( forward.Resources.Any( r => r.Kind == ShaderResourceKind.Texture && r.Variable.Name == "g_tColor" ) );
		Assert.IsTrue( forward.Resources.Any( r => r.Kind == ShaderResourceKind.ConstantBuffer && r.Name == "PerViewConstantBuffer_t" ) );
		Assert.IsTrue( forward.Resources.Any( r => r.Kind == ShaderResourceKind.Buffer && r.Name == "g_TransformBuffer" ) );

		var color = Device.CreateTexture( TextureInfo.RenderTarget( Size, Size, Format.RGBA16Float, name: "Colour" ) );
		var depth = Device.CreateTexture( TextureInfo.RenderTarget( Size, Size, Format.D32FloatS8Uint, name: "Depth" ) );
		Draw( library, defaults, forward, color, depth );

		var pixels = ReadBack( color, ImageLayout.ColorTarget );
		var centre = Half4( pixels, Size / 2, Size / 2 );
		var corner = Half4( pixels, 0, 0 );
		Assert.AreEqual( new Vector4( 1, 0, 1, 1 ), corner, "the corner keeps the clear colour" );
		Assert.AreNotEqual( corner, centre, "the quad is shaded" );

		var depthMode = library.Variant( shader, "Depth", features );
		var depthOnly = Device.CreateTexture( TextureInfo.RenderTarget( Size, Size, Format.D32Float, name: "Depth only" ) );
		Draw( library, defaults, depthMode, default, depthOnly );
		var depthPixels = ReadBack( depthOnly, ImageLayout.DepthTarget );
		Assert.AreEqual( 0.5f, BitConverter.ToSingle( depthPixels, (Size / 2 * Size + Size / 2) * 4 ), 1e-4f );
	}

	/// <summary>
	/// Asking twice for the same mode, features, combos and specialization values gives one variant, so materials that
	/// resolve to it share its layouts and pipelines; other features, combos or values give another.
	/// </summary>
	[TestMethod]
	public void EqualVariantsAreShared()
	{
		using var library = new Borealis.Shaders.ShaderLibrary( Device, ShaderFileTests.Files, Borealis.Source2.Shaders.Source2ShaderReader.Instance );
		var shader = library.Load( "shaders/surface_test_rock.shader" );
		var features = new int[shader.Features.StaticCombos.Length];

		var first = library.Variant( shader, "Forward", features );
		var second = library.Variant( shader, "Forward", (int[])features.Clone() );
		Assert.AreSame( first, second, "the same features give the same variant" );
		Assert.AreNotSame( first, library.Variant( shader, "Depth", features ), "another mode is another variant" );
		Assert.AreNotSame( first, library.Variant( shader, "Forward", features, attributes: name => name == "ToolsVisMode" ? 10 : null ), "other specialization values are another variant" );

		// surface_test_rock's features set no combo; sky's F_TEXTURE_FORMAT2 sets S_TEXTURE_FORMAT
		var sky = library.Load( "shaders/sky.shader" );
		var skyFeatures = new int[sky.Features.StaticCombos.Length];
		var plainSky = library.Variant( sky, "Forward", skyFeatures );
		skyFeatures[sky.FeatureIndex( "F_TEXTURE_FORMAT2" )] = 1;
		Assert.AreNotSame( plainSky, library.Variant( sky, "Forward", skyFeatures ), "other features are another variant" );

		library.ShareVariants = false;
		Assert.AreNotSame( first, library.Variant( shader, "Forward", features ), "unshared, each request makes its own" );
	}

	/// <summary>
	/// A shader compiled while running (the engine's Shader.CompileAsync) isn't under the content folders: added by name with
	/// its bytes it loads by that name, the same bytes again change nothing, and new bytes replace it, also over a shader
	/// that was loaded from a file.
	/// </summary>
	[TestMethod]
	public void CompiledShadersAddByName()
	{
		using var library = new Borealis.Shaders.ShaderLibrary( Device, ShaderFileTests.Files, Borealis.Source2.Shaders.Source2ShaderReader.Instance );
		Assert.IsNull( library.Load( "compiled/anonymous/1.shader" ), "nothing is there before it's added" );

		var basic = ShaderFileTests.Files.Read( "shaders/unlit.shader" );
		Assert.IsTrue( library.Add( "compiled/anonymous/1.shader", basic ) );
		var added = library.Load( "compiled/anonymous/1.shader" );
		Assert.IsNotNull( added );
		Assert.AreSame( added, library.Load( "compiled\\anonymous\\1.shader_c" ), "found by the path in either form" );
		Assert.IsFalse( library.Add( "compiled/anonymous/1.shader", basic ), "the same bytes again" );
		Assert.AreSame( added, library.Load( "compiled/anonymous/1.shader" ) );

		// line's modes are Forward and Depth, unlit's Default alone
		var line = ShaderFileTests.Files.Read( "shaders/line.shader" );
		Assert.IsTrue( library.Add( "compiled/anonymous/1.shader", line ) );
		Assert.AreEqual( "Forward", library.Load( "compiled/anonymous/1.shader" ).Modes[0].Name, "new bytes replace it" );

		// A hotloaded .shader over the one its file loaded
		var loaded = library.Load( "shaders/unlit.shader" );
		Assert.IsTrue( library.Add( "shaders/unlit.shader", line ) );
		Assert.AreNotSame( loaded, library.Load( "shaders/unlit.shader" ) );
		Assert.AreEqual( "Forward", library.Load( "shaders/unlit.shader" ).Modes[0].Name );
	}

	/// <summary>
	/// A compiled shader with no .shader where a Slang compile stands in its place is a leftover (a package's copy of an engine
	/// shader the module replaced, or a stale local one) and isn't loaded; with its .shader (a VFX source) it is.
	/// </summary>
	[TestMethod]
	public void CompiledLeftoversBesideSlangDontLoad()
	{
		var folder = System.IO.Path.Combine( System.IO.Path.GetTempPath(), $"borealis-leftover-{Guid.NewGuid():N}" );
		var shaders = System.IO.Path.Combine( folder, "shaders" );
		System.IO.Directory.CreateDirectory( shaders );
		try
		{
			System.IO.File.WriteAllBytes( System.IO.Path.Combine( shaders, "leftover_test.shader_c" ), ShaderFileTests.Files.Read( "shaders/unlit.shader" ) );
			// The module: a Slang compile from before shaders were .shader files (the only Slang file a VFX .shader_c can sit beside)
			System.IO.File.WriteAllText( System.IO.Path.Combine( shaders, "leftover_test.slang_c" ), "SLGC" );
			using ( var backend = new Borealis.Backend.BackendDevice( Device ) )
			{
				backend.Content.Add( folder );
				Assert.IsNull( backend.Shaders.Load( "shaders/leftover_test.shader" ), "a compiled file beside a module, with no source" );
				Assert.IsNull( backend.Shaders.Load( "shaders/leftover_test.shader_c" ) );
			}

			// A VFX source, told by content (a Slang .shader would be the module itself)
			System.IO.File.WriteAllText( System.IO.Path.Combine( shaders, "leftover_test.shader" ), "MODES\n{\n\tDefault();\n}\nPS\n{\n}\n" );
			using ( var backend = new Borealis.Backend.BackendDevice( Device ) )
			{
				backend.Content.Add( folder );
				Assert.IsNotNull( backend.Shaders.Load( "shaders/leftover_test.shader" ), "with its source it loads" );
			}
		}
		finally
		{
			System.IO.Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// Every .shader is a module: a VFX one beside a vfx compile describes its shader as the standalone module it converts to,
	/// in any content folder (the engine's too), and the compiled file beside it isn't read.
	/// </summary>
	[TestMethod]
	public void VfxSourceIsItsShadersModuleWhereverItIs()
	{
		var folder = System.IO.Path.Combine( System.IO.Path.GetTempPath(), $"borealis-vfxmodule-{Guid.NewGuid():N}" );
		var shaders = System.IO.Path.Combine( folder, "shaders" );
		System.IO.Directory.CreateDirectory( System.IO.Path.Combine( shaders, "sbox" ) );
		try
		{
			foreach ( var name in new[] { "vfx_module_a", "vfx_module_b" } )
			{
				System.IO.File.WriteAllBytes( System.IO.Path.Combine( shaders, name + ".shader_c" ), ShaderFileTests.Files.Read( "shaders/unlit.shader" ) );
				System.IO.File.WriteAllText( System.IO.Path.Combine( shaders, name + ".shader" ), "MODES\n{\n\tDefault();\n}\nPS\n{\n\tfloat4 MainPs() : SV_Target0 { return 1; }\n}\n" );
			}

			using var backend = new Borealis.Backend.BackendDevice( Device );
			backend.Content.Add( folder );
			var plain = backend.Shaders.Load( "shaders/vfx_module_a.shader" );
			Assert.IsNotNull( plain );
			Assert.IsTrue( plain.ModuleOnly, "described by its module, not the compile beside it" );

			System.IO.File.WriteAllText( System.IO.Path.Combine( shaders, "sbox", "pass.slangh" ), "// the engine's pass header\n" );
			Assert.IsTrue( Borealis.Slang.ShaderFormat.IsEngineContent( folder ) );
			var engine = backend.Shaders.Load( "shaders/vfx_module_b.shader" );
			Assert.IsNotNull( engine );
			Assert.IsTrue( engine.ModuleOnly, "the engine's content too" );
		}
		finally
		{
			System.IO.Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A shader that's a surface alone (standard: a Slang file, no .shader, no compiled file) loads as nothing, so nothing is
	/// kept and every material of it loads it again: that mustn't ask every mounted file system for a compiled file, which
	/// would be a leftover anyway.
	/// </summary>
	[TestMethod]
	public void SurfaceOnlyShadersDontAskTheMounts()
	{
		var folder = System.IO.Path.Combine( System.IO.Path.GetTempPath(), $"borealis-surface-only-{Guid.NewGuid():N}" );
		var shaders = System.IO.Path.Combine( folder, "shaders" );
		System.IO.Directory.CreateDirectory( shaders );
		try
		{
			System.IO.File.WriteAllText( System.IO.Path.Combine( shaders, "surface_only_test.shader" ), "import sbox.surface.v1;\n" );
			using var backend = new Borealis.Backend.BackendDevice( Device );
			backend.Content.Add( folder );
			var mountLookups = 0;
			backend.Content.Resolve = _ => { mountLookups++; return null; };
			Assert.IsNull( backend.Shaders.Load( "shaders/surface_only_test.shader" ) );
			Assert.IsNull( backend.Shaders.Load( "shaders/surface_only_test.shader" ) );
			Assert.AreEqual( 0, mountLookups );
		}
		finally
		{
			System.IO.Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A shader asked for after a mount finds what the mount brought, even while a look from before the mount is still going:
	/// it doesn't join that look or keep its miss.
	/// </summary>
	[TestMethod]
	public void ShadersMissedBeforeAMountAreFoundAfterIt()
	{
		var folder = System.IO.Path.Combine( System.IO.Path.GetTempPath(), $"borealis-mount-miss-{Guid.NewGuid():N}" );
		System.IO.Directory.CreateDirectory( folder );
		var compiled = System.IO.Path.Combine( folder, "mount_miss_test.shader_c" );
		System.IO.File.WriteAllBytes( compiled, ShaderFileTests.Files.Read( "shaders/unlit.shader" ) );
		using var looking = new System.Threading.ManualResetEventSlim();
		using var mountDone = new System.Threading.ManualResetEventSlim();
		try
		{
			using var backend = new Borealis.Backend.BackendDevice( Device );
			long mounts = 0;
			var mounted = false;
			backend.Content.SourcesVersion = () => System.Threading.Interlocked.Read( ref mounts );
			backend.Content.Resolve = path =>
			{
				if ( !path.EndsWith( "mount_miss_test.shader_c", StringComparison.OrdinalIgnoreCase ) ) return null;
				if ( System.Threading.Volatile.Read( ref mounted ) ) return compiled;

				// The look from before the mount: still going when the mount lands
				looking.Set();
				mountDone.Wait( TimeSpan.FromSeconds( 20 ) );
				return null;
			};

			var before = System.Threading.Tasks.Task.Run( () => backend.Shaders.Load( "shaders/mount_miss_test.shader" ) );
			Assert.IsTrue( looking.Wait( TimeSpan.FromSeconds( 20 ) ), "the first look started" );

			// The mount: its files are there, then the version moves
			System.Threading.Volatile.Write( ref mounted, true );
			System.Threading.Interlocked.Increment( ref mounts );
			var after = System.Threading.Tasks.Task.Run( () => backend.Shaders.Load( "shaders/mount_miss_test.shader" ) );
			var finished = after.Wait( TimeSpan.FromSeconds( 10 ) );
			mountDone.Set();
			Assert.IsTrue( finished, "a look after the mount doesn't wait for the one before it" );
			Assert.IsNotNull( after.Result, "found after the mount" );

			Assert.IsTrue( before.Wait( TimeSpan.FromSeconds( 20 ) ) );
			Assert.IsNotNull( backend.Shaders.Load( "shaders/mount_miss_test.shader" ), "the miss from before the mount isn't kept" );
		}
		finally
		{
			mountDone.Set();
			System.IO.Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A shader found where a mount may shadow it (a fallback folder, or a bare name under its shaders/ path) is looked for
	/// again once the mounts change, so the mount's own file is drawn from then on.
	/// </summary>
	[TestMethod]
	public void AFallbackHitIsSupersededByAMount()
	{
		var folder = System.IO.Path.Combine( System.IO.Path.GetTempPath(), $"borealis-superseded-{Guid.NewGuid():N}" );
		foreach ( var dir in (string[])["fallback/shaders", "root/shaders", "mounted"] ) System.IO.Directory.CreateDirectory( System.IO.Path.Combine( folder, dir ) );
		// A vfx compile: a Slang one loads as a module, which no mount can shadow
		var unlit = VfxUnlit();
		System.IO.File.WriteAllBytes( System.IO.Path.Combine( folder, "fallback/shaders/superseded_test.shader_c" ), unlit );
		System.IO.File.WriteAllBytes( System.IO.Path.Combine( folder, "root/shaders/bare_superseded_test.shader_c" ), unlit );
		var mountedFile = System.IO.Path.Combine( folder, "mounted", "superseded_test.shader_c" );
		var mountedBare = System.IO.Path.Combine( folder, "mounted", "bare_superseded_test_c" );
		System.IO.File.WriteAllBytes( mountedFile, unlit );
		System.IO.File.WriteAllBytes( mountedBare, unlit );
		try
		{
			using var backend = new Borealis.Backend.BackendDevice( Device );
			backend.Content.Add( System.IO.Path.Combine( folder, "root" ) );
			backend.Content.AddFallback( System.IO.Path.Combine( folder, "fallback" ) );
			long mounts = 0;
			var mounted = false;
			backend.Content.SourcesVersion = () => System.Threading.Interlocked.Read( ref mounts );
			backend.Content.Resolve = path => !mounted ? null
				: path.EndsWith( "/superseded_test.shader_c", StringComparison.OrdinalIgnoreCase ) ? mountedFile
				: path.Equals( "bare_superseded_test_c", StringComparison.OrdinalIgnoreCase ) ? mountedBare : null;

			var fallback = backend.Shaders.Load( "shaders/superseded_test.shader", out var dependent );
			StringAssert.Contains( fallback.Name, "fallback" );
			Assert.IsTrue( dependent, "a fallback folder's file may be shadowed by a mount" );
			var bare = backend.Shaders.Load( "bare_superseded_test", out dependent );
			StringAssert.Contains( bare.Name, "root" );
			Assert.IsTrue( dependent, "a bare name found under shaders/ may be found under its own name in a mount" );
			Assert.AreSame( fallback, backend.Shaders.Load( "shaders/superseded_test.shader" ), "kept while nothing's mounted" );

			mounted = true;
			System.Threading.Interlocked.Increment( ref mounts );
			StringAssert.Contains( backend.Shaders.Load( "shaders/superseded_test.shader" ).Name, "mounted" );
			StringAssert.Contains( backend.Shaders.Load( "bare_superseded_test" ).Name, "mounted" );
		}
		finally
		{
			System.IO.Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A shader found in a root under its own name isn't reloaded when a package mounts or a folder is added (they come after
	/// the roots), nor when another shader's file is written; rewritten in place, it is.
	/// </summary>
	[TestMethod]
	public void ARootShaderIsReloadedOnlyWhenItsFileIsRewritten()
	{
		var folder = System.IO.Path.Combine( System.IO.Path.GetTempPath(), $"borealis-rewrite-{Guid.NewGuid():N}" );
		System.IO.Directory.CreateDirectory( System.IO.Path.Combine( folder, "shaders" ) );
		var extra = System.IO.Path.Combine( System.IO.Path.GetTempPath(), $"borealis-rewrite-extra-{Guid.NewGuid():N}" );
		System.IO.Directory.CreateDirectory( extra );
		var compiled = System.IO.Path.Combine( folder, "shaders", "rewrite_test.shader_c" );
		System.IO.File.WriteAllBytes( compiled, VfxUnlit() );
		try
		{
			using var backend = new Borealis.Backend.BackendDevice( Device );
			backend.Content.Add( folder );
			long mounts = 0;
			backend.Content.SourcesVersion = () => System.Threading.Interlocked.Read( ref mounts );
			var first = backend.Shaders.Load( "shaders/rewrite_test.shader", out var dependent );
			Assert.IsNotNull( first );
			Assert.IsFalse( dependent );

			System.Threading.Interlocked.Increment( ref mounts );
			backend.Content.AddFallback( extra );
			Assert.AreSame( first, backend.Shaders.Load( "shaders/rewrite_test.shader" ), "a mount or a later folder can't shadow a root's" );
			backend.Shaders.FileWritten( "/shaders/another.shader_c" );
			Assert.AreSame( first, backend.Shaders.Load( "shaders/rewrite_test.shader" ), "another shader's file written" );

			System.IO.File.WriteAllBytes( compiled, VfxUnlit() );
			System.IO.File.SetLastWriteTimeUtc( compiled, DateTime.UtcNow.AddMinutes( 1 ) );
			backend.Shaders.FileWritten( "/shaders/rewrite_test.shader_c" );
			var rewritten = backend.Shaders.Load( "shaders/rewrite_test.shader" );
			Assert.IsNotNull( rewritten );
			Assert.AreNotSame( first, rewritten, "its own file rewritten" );
			Assert.AreSame( rewritten, backend.Shaders.Load( "shaders/rewrite_test.shader" ) );
		}
		finally
		{
			System.IO.Directory.Delete( folder, true );
			System.IO.Directory.Delete( extra, true );
		}
	}

	/// <summary>
	/// A look that finishes after a remount it didn't see isn't handed out or kept: it looks again in what's mounted now,
	/// and the shader the new mount has is what its asker gets.
	/// </summary>
	[TestMethod]
	public void ALoadFinishingAfterARemountLooksAgain()
	{
		var folder = System.IO.Path.Combine( System.IO.Path.GetTempPath(), $"borealis-remount-{Guid.NewGuid():N}" );
		System.IO.Directory.CreateDirectory( System.IO.Path.Combine( folder, "old" ) );
		System.IO.Directory.CreateDirectory( System.IO.Path.Combine( folder, "new" ) );
		var unlit = VfxUnlit();
		var oldFile = System.IO.Path.Combine( folder, "old", "remount_test.shader_c" );
		var newFile = System.IO.Path.Combine( folder, "new", "remount_test.shader_c" );
		System.IO.File.WriteAllBytes( oldFile, unlit );
		System.IO.File.WriteAllBytes( newFile, unlit );
		using var looking = new System.Threading.ManualResetEventSlim();
		using var remounted = new System.Threading.ManualResetEventSlim();
		try
		{
			using var backend = new Borealis.Backend.BackendDevice( Device );
			long mounts = 0;
			var first = 1;
			backend.Content.SourcesVersion = () => System.Threading.Interlocked.Read( ref mounts );
			backend.Content.Resolve = path =>
			{
				if ( !path.EndsWith( "remount_test.shader_c", StringComparison.OrdinalIgnoreCase ) ) return null;
				if ( System.Threading.Interlocked.Exchange( ref first, 0 ) == 1 )
				{
					// The look from before the remount: it finds the old package's file, and finishes after the remount
					looking.Set();
					remounted.Wait( TimeSpan.FromSeconds( 20 ) );
					return oldFile;
				}

				return System.Threading.Interlocked.Read( ref mounts ) > 0 ? newFile : oldFile;
			};

			var load = System.Threading.Tasks.Task.Run( () => backend.Shaders.Load( "shaders/remount_test.shader" ) );
			Assert.IsTrue( looking.Wait( TimeSpan.FromSeconds( 20 ) ) );
			System.Threading.Interlocked.Increment( ref mounts );
			remounted.Set();
			Assert.IsTrue( load.Wait( TimeSpan.FromSeconds( 20 ) ) );
			StringAssert.Contains( load.Result.Name, System.IO.Path.Combine( folder, "new" ), "the remount's file, not the one looked at before it" );
			Assert.AreSame( load.Result, backend.Shaders.Load( "shaders/remount_test.shader" ), "and that's kept" );
		}
		finally
		{
			remounted.Set();
			System.IO.Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A remount that finds the same file unchanged hands back the same shader (materials hold the one they drew, and keep
	/// their values only while it's the one drawn); one that finds another file gives a new shader, and the device's
	/// materials holding the old one take it with their values kept.
	/// </summary>
	[TestMethod]
	public void ARemountKeepsAnUnchangedShaderAndMovesMaterialsToAChangedOne()
	{
		var folder = System.IO.Path.Combine( System.IO.Path.GetTempPath(), $"borealis-same-file-{Guid.NewGuid():N}" );
		System.IO.Directory.CreateDirectory( System.IO.Path.Combine( folder, "a" ) );
		System.IO.Directory.CreateDirectory( System.IO.Path.Combine( folder, "b" ) );
		var a = System.IO.Path.Combine( folder, "a", "same_file_test.shader_c" );
		var b = System.IO.Path.Combine( folder, "b", "same_file_test.shader_c" );
		System.IO.File.WriteAllBytes( a, VfxUnlit() );
		System.IO.File.WriteAllBytes( b, VfxUnlit() );
		try
		{
			using var backend = new Borealis.Backend.BackendDevice( Device );
			long mounts = 0;
			var current = a;
			backend.Content.SourcesVersion = () => System.Threading.Interlocked.Read( ref mounts );
			backend.Content.Resolve = path => path.EndsWith( "same_file_test.shader_c", StringComparison.OrdinalIgnoreCase ) ? current : null;
			var first = backend.Shaders.Load( "shaders/same_file_test.shader", out var dependent );
			Assert.IsNotNull( first );
			Assert.IsTrue( dependent );

			System.Threading.Interlocked.Increment( ref mounts );
			Assert.AreSame( first, backend.Shaders.Load( "shaders/same_file_test.shader" ), "an unrelated mount: the same file, the same shader" );

			// Two materials on the shader, asked for by two paths (post/foo and shaders/post/foo.shader find the same file); the
			// mount changes what the first finds only
			var material = (Borealis.Backend.BackendMaterial)backend.CreateMaterial( "same_file_test", first );
			var other = (Borealis.Backend.BackendMaterial)backend.CreateMaterial( "same_file_test_other", first );
			material.Set( "g_vSameFileTest", [1, 2, 3, 4] );
			other.Set( "g_vSameFileTest", [5, 6, 7, 8] );
			current = b;
			System.Threading.Interlocked.Increment( ref mounts );
			var second = backend.Shaders.Load( "shaders/same_file_test.shader" );
			Assert.AreNotSame( first, second, "another file" );
			Assert.AreEqual( 1, backend.ReloadMaterialsOfShader( first, second, _ => false, [material] ) );
			Assert.AreSame( second, material.Shader, "its material draws the new one" );
			CollectionAssert.AreEqual( new float[] { 1, 2, 3, 4 }, material.Value( "g_vSameFileTest" ), "with its values" );
			Assert.AreSame( first, other.Shader, "the other path's material keeps its own" );
			CollectionAssert.AreEqual( new float[] { 5, 6, 7, 8 }, other.Value( "g_vSameFileTest" ) );
		}
		finally
		{
			System.IO.Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A root shader that's a module alone (a .shader, no compiled file) rewritten with another mode: told written, its new
	/// mode is there, though the compiled file its stamp was named for never existed.
	/// </summary>
	[TestMethod]
	public void ARootModuleRewrittenWithAModeHasIt()
	{
		var folder = System.IO.Path.Combine( System.IO.Path.GetTempPath(), $"borealis-module-rewrite-{Guid.NewGuid():N}" );
		var shaders = System.IO.Path.Combine( folder, "shaders" );
		System.IO.Directory.CreateDirectory( shaders );
		try
		{
			var text = PassModuleText();
			if ( !text.Contains( "Mode( Forward );", StringComparison.Ordinal ) ) Assert.Inconclusive( "ui_basic.shader declares its modes differently" );
			var path = System.IO.Path.Combine( shaders, "module_rewrite_test.shader" );
			System.IO.File.WriteAllText( path, text );
			using var backend = new Borealis.Backend.BackendDevice( Device );
			backend.Content.Add( folder );
			var before = backend.Shaders.Load( "shaders/module_rewrite_test.shader" );
			Assert.IsNotNull( before );
			Assert.IsNull( before.Mode( "Depth" ) );

			System.IO.File.WriteAllText( path, text.Replace( "Mode( Forward );", "Mode( Forward );\nMode( Depth );", StringComparison.Ordinal ) );
			System.IO.File.SetLastWriteTimeUtc( path, DateTime.UtcNow.AddMinutes( 1 ) );
			backend.Shaders.FileWritten( path );
			var after = backend.Shaders.Load( "shaders/module_rewrite_test.shader" );
			Assert.IsNotNull( after?.Mode( "Depth" ), "the mode the rewrite added" );
		}
		finally
		{
			System.IO.Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A look that missed before a mount, and is held between reading what's mounted and publishing, doesn't remove the hit a
	/// look after the mount published meanwhile: that hit is what's kept.
	/// </summary>
	[TestMethod]
	public void AnOlderMissDoesntRemoveANewerHit()
	{
		var folder = System.IO.Path.Combine( System.IO.Path.GetTempPath(), $"borealis-older-miss-{Guid.NewGuid():N}" );
		System.IO.Directory.CreateDirectory( folder );
		var compiled = System.IO.Path.Combine( folder, "older_miss_test.shader_c" );
		System.IO.File.WriteAllBytes( compiled, VfxUnlit() );
		using var sampled = new System.Threading.ManualResetEventSlim();
		using var release = new System.Threading.ManualResetEventSlim();
		try
		{
			using var backend = new Borealis.Backend.BackendDevice( Device );
			long mounts = 0;
			var older = -1;
			var olderCalls = 0;
			backend.Content.SourcesVersion = () =>
			{
				var now = System.Threading.Interlocked.Read( ref mounts );
				// The older look's second read of what's mounted (the one it publishes by): held while the mount and the
				// newer look land
				if ( Environment.CurrentManagedThreadId == System.Threading.Volatile.Read( ref older ) && ++olderCalls == 2 )
				{
					sampled.Set();
					release.Wait( TimeSpan.FromSeconds( 20 ) );
				}

				return now;
			};
			backend.Content.Resolve = path => !path.EndsWith( "older_miss_test.shader_c", StringComparison.OrdinalIgnoreCase ) ? null
				: Environment.CurrentManagedThreadId == System.Threading.Volatile.Read( ref older ) ? null : compiled;

			var miss = System.Threading.Tasks.Task.Run( () =>
			{
				System.Threading.Volatile.Write( ref older, Environment.CurrentManagedThreadId );
				return backend.Shaders.Load( "shaders/older_miss_test.shader" );
			} );
			Assert.IsTrue( sampled.Wait( TimeSpan.FromSeconds( 20 ) ) );
			System.Threading.Interlocked.Increment( ref mounts );
			var hit = System.Threading.Tasks.Task.Run( () => backend.Shaders.Load( "shaders/older_miss_test.shader" ) );
			hit.Wait( TimeSpan.FromSeconds( 2 ) );
			release.Set();
			Assert.IsTrue( System.Threading.Tasks.Task.WaitAll( [miss, hit], TimeSpan.FromSeconds( 20 ) ) );
			Assert.IsNotNull( hit.Result );
			Assert.AreSame( hit.Result, backend.Shaders.Load( "shaders/older_miss_test.shader" ), "the newer look's hit is kept" );
		}
		finally
		{
			release.Set();
			System.IO.Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A look whose mount couldn't be read once (a source folder that failed to lay out) isn't kept as a miss: it's looked for
	/// again, and the game's own module is found.
	/// </summary>
	[TestMethod]
	public void AMountThatFailedOnceIsLookedInAgain()
	{
		var folder = System.IO.Path.Combine( System.IO.Path.GetTempPath(), $"borealis-failed-once-{Guid.NewGuid():N}" );
		var shaders = System.IO.Path.Combine( folder, "shaders" );
		System.IO.Directory.CreateDirectory( shaders );
		var source = System.IO.Path.Combine( shaders, "failed_once_test.shader" );
		System.IO.File.WriteAllText( source, PassModuleText() );
		try
		{
			using var backend = new Borealis.Backend.BackendDevice( Device );
			var failed = 0;
			backend.Content.ResolveSource = path =>
			{
				if ( !path.EndsWith( "failed_once_test.shader", StringComparison.OrdinalIgnoreCase ) ) return null;
				if ( System.Threading.Interlocked.Exchange( ref failed, 1 ) == 0 )
				{
					backend.Content.ResolveFailed();
					return null;
				}

				return source;
			};

			Assert.IsNotNull( backend.Shaders.Load( "shaders/failed_once_test.shader" ), "found by the look after the failure" );
		}
		finally
		{
			System.IO.Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// An HLSL include written (<c>.hlsl</c>, <c>.fxc</c>) moves the library's generation as a Slang header's does: a mounted
	/// shader found before is looked for again, so a layout made with the new include reaches it.
	/// </summary>
	[TestMethod]
	public void AnHlslIncludeWrittenLooksAMountedShaderUpAgain()
	{
		var folder = System.IO.Path.Combine( System.IO.Path.GetTempPath(), $"borealis-hlsl-written-{Guid.NewGuid():N}" );
		System.IO.Directory.CreateDirectory( folder );
		var compiled = System.IO.Path.Combine( folder, "hlsl_written_test.shader_c" );
		System.IO.File.WriteAllBytes( compiled, VfxUnlit() );
		try
		{
			using var backend = new Borealis.Backend.BackendDevice( Device );
			var looks = 0;
			backend.Content.Resolve = path =>
			{
				if ( !path.EndsWith( "hlsl_written_test.shader_c", StringComparison.OrdinalIgnoreCase ) ) return null;
				System.Threading.Interlocked.Increment( ref looks );
				return compiled;
			};

			Assert.IsNotNull( backend.Shaders.Load( "shaders/hlsl_written_test.shader" ) );
			var looked = looks;
			Assert.IsNotNull( backend.Shaders.Load( "shaders/hlsl_written_test.shader" ) );
			Assert.AreEqual( looked, looks, "kept while nothing is written" );
			foreach ( var include in (string[])["/shaders/common/fog.hlsl", "/shaders/common/old.FXC"] )
			{
				var generation = backend.Shaders.FilesGeneration;
				backend.Shaders.FileWritten( include );
				Assert.AreNotEqual( generation, backend.Shaders.FilesGeneration, $"{include} moves the generation" );
				Assert.IsNotNull( backend.Shaders.Load( "shaders/hlsl_written_test.shader" ) );
				Assert.IsTrue( looks > looked, $"{include} written: looked for again" );
				looked = looks;
			}
		}
		finally
		{
			System.IO.Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A preferred mount that couldn't be read while a fallback folder has the shader: the fallback's isn't kept as the
	/// path's shader. Failing once, the look after finds the mount's; failing on, the fallback's is handed out as one to ask
	/// for again soon, and the mount's is found once it reads.
	/// </summary>
	[TestMethod]
	public void AFallbackFoundForAnUnreadableMountIsntKept()
	{
		var folder = System.IO.Path.Combine( System.IO.Path.GetTempPath(), $"borealis-unreadable-preferred-{Guid.NewGuid():N}" );
		foreach ( var dir in (string[])["fallback/shaders", "mounted"] ) System.IO.Directory.CreateDirectory( System.IO.Path.Combine( folder, dir ) );
		System.IO.File.WriteAllBytes( System.IO.Path.Combine( folder, "fallback/shaders/unreadable_preferred_test.shader_c" ), VfxUnlit() );
		System.IO.File.WriteAllBytes( System.IO.Path.Combine( folder, "fallback/shaders/unreadable_on_test.shader_c" ), VfxUnlit() );
		var mountedFile = System.IO.Path.Combine( folder, "mounted", "preferred.shader_c" );
		System.IO.File.WriteAllBytes( mountedFile, VfxUnlit() );
		try
		{
			using var backend = new Borealis.Backend.BackendDevice( Device );
			backend.Content.AddFallback( System.IO.Path.Combine( folder, "fallback" ) );
			var failures = 1;
			var failing = false;
			backend.Content.Resolve = path =>
			{
				if ( !path.Contains( "unreadable_", StringComparison.OrdinalIgnoreCase ) ) return null;
				if ( System.Threading.Volatile.Read( ref failing ) || System.Threading.Interlocked.Decrement( ref failures ) >= 0 )
				{
					backend.Content.ResolveFailed();
					return null;
				}

				return mountedFile;
			};

			StringAssert.Contains( backend.Shaders.Load( "shaders/unreadable_preferred_test.shader" ).Name, "mounted", "failing once: the look after finds the mount's" );

			System.Threading.Volatile.Write( ref failing, true );
			var fallback = backend.Shaders.Load( "shaders/unreadable_on_test.shader", out _, out var retry );
			StringAssert.Contains( fallback.Name, "fallback" );
			Assert.IsTrue( retry, "handed out as one to ask for again soon" );
			System.Threading.Volatile.Write( ref failing, false );
			System.Threading.Thread.Sleep( 1100 );
			StringAssert.Contains( backend.Shaders.Load( "shaders/unreadable_on_test.shader" ).Name, "mounted", "the mount's once it reads" );
		}
		finally
		{
			System.IO.Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A shader not found is found once its file appears (the editor or hotload dropping it into a mounted folder): an
	/// unrelated file appearing keeps the miss without looking again, a shader file appearing drops it.
	/// </summary>
	[TestMethod]
	public void ShadersMissedAreFoundOnceTheirFileAppears()
	{
		var folder = System.IO.Path.Combine( System.IO.Path.GetTempPath(), $"borealis-appear-miss-{Guid.NewGuid():N}" );
		System.IO.Directory.CreateDirectory( folder );
		var compiled = System.IO.Path.Combine( folder, "appear_miss_test.shader_c" );
		try
		{
			using var backend = new Borealis.Backend.BackendDevice( Device );
			var lookups = 0;
			backend.Content.Resolve = path =>
			{
				if ( !path.EndsWith( "appear_miss_test.shader_c", StringComparison.OrdinalIgnoreCase ) ) return null;
				lookups++;
				return System.IO.File.Exists( compiled ) ? compiled : null;
			};

			Assert.IsNull( backend.Shaders.Load( "shaders/appear_miss_test.shader" ) );
			var looked = lookups;
			Assert.IsTrue( looked > 0 );
			Assert.IsNull( backend.Shaders.Load( "shaders/appear_miss_test.shader" ) );
			Assert.AreEqual( looked, lookups, "a miss is kept" );

			System.IO.File.WriteAllBytes( compiled, VfxUnlit() );
			backend.Shaders.FileWritten( "/materials/rock.vmat_c" );
			backend.Shaders.FileWritten( "/textures/rock_color.vtex_c" );
			Assert.IsNull( backend.Shaders.Load( "shaders/appear_miss_test.shader" ), "an unrelated file doesn't drop the miss" );
			Assert.AreEqual( looked, lookups, "nor look again" );

			backend.Shaders.FileWritten( "/shaders/appear_miss_test.shader_c" );
			Assert.IsNotNull( backend.Shaders.Load( "shaders/appear_miss_test.shader" ), "found once its file appeared" );
		}
		finally
		{
			System.IO.Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// Each kind of shader file appearing (a .shader, a Slang module or header, a compile) drops what wasn't found, in any
	/// case of extension.
	/// </summary>
	[TestMethod]
	public void EveryShaderFileKindDropsMisses()
	{
		foreach ( var name in (string[])["/shaders/a.shader", "/shaders/a.SHADER_C", "/shaders/a.slang", "/shaders/common/a.slangh", "/shaders/a.slang_c"] )
		{
			using var backend = new Borealis.Backend.BackendDevice( Device );
			var lookups = 0;
			backend.Content.Resolve = path => { if ( path.Contains( "kinds_miss_test", StringComparison.OrdinalIgnoreCase ) ) lookups++; return null; };
			Assert.IsNull( backend.Shaders.Load( "shaders/kinds_miss_test.shader" ) );
			var looked = lookups;
			backend.Shaders.FileWritten( name );
			Assert.IsNull( backend.Shaders.Load( "shaders/kinds_miss_test.shader" ) );
			Assert.IsTrue( lookups > looked, $"{name} appearing looks again" );
		}
	}

	/// <summary>
	/// A look still going when a shader file appears isn't joined by a look after the file appeared, which finds the file;
	/// the look from before sees the write before it publishes its miss, and looks again.
	/// </summary>
	[TestMethod]
	public void ALookFromBeforeAFileWasWrittenIsntJoinedOrKept()
	{
		var folder = System.IO.Path.Combine( System.IO.Path.GetTempPath(), $"borealis-appear-inflight-{Guid.NewGuid():N}" );
		System.IO.Directory.CreateDirectory( folder );
		var compiled = System.IO.Path.Combine( folder, "appear_inflight_test.shader_c" );
		using var looking = new System.Threading.ManualResetEventSlim();
		using var appearedDone = new System.Threading.ManualResetEventSlim();
		try
		{
			using var backend = new Borealis.Backend.BackendDevice( Device );
			var first = 1;
			backend.Content.Resolve = path =>
			{
				if ( !path.EndsWith( "appear_inflight_test.shader_c", StringComparison.OrdinalIgnoreCase ) ) return null;
				if ( System.Threading.Interlocked.Exchange( ref first, 0 ) == 1 )
				{
					// The look from before the file appeared: still going when it does
					looking.Set();
					appearedDone.Wait( TimeSpan.FromSeconds( 20 ) );
					return null;
				}

				return System.IO.File.Exists( compiled ) ? compiled : null;
			};

			var before = System.Threading.Tasks.Task.Run( () => backend.Shaders.Load( "shaders/appear_inflight_test.shader" ) );
			Assert.IsTrue( looking.Wait( TimeSpan.FromSeconds( 20 ) ), "the first look started" );

			System.IO.File.WriteAllBytes( compiled, VfxUnlit() );
			backend.Shaders.FileWritten( "/shaders/appear_inflight_test.shader_c" );
			var after = System.Threading.Tasks.Task.Run( () => backend.Shaders.Load( "shaders/appear_inflight_test.shader" ) );
			var finished = after.Wait( TimeSpan.FromSeconds( 10 ) );
			appearedDone.Set();
			Assert.IsTrue( finished, "a look after the file appeared doesn't wait for the one before it" );
			Assert.IsNotNull( after.Result, "found after it appeared" );

			// The look from before sees the files' generation moved under it before it publishes, so it looks again and finds
			// the file too, and nothing keeps its miss
			Assert.IsTrue( before.Wait( TimeSpan.FromSeconds( 20 ) ) );
			Assert.IsNotNull( before.Result, "the look from before looks again once it sees the write" );
			Assert.IsNotNull( backend.Shaders.Load( "shaders/appear_inflight_test.shader" ), "the miss from before isn't kept" );
		}
		finally
		{
			appearedDone.Set();
			System.IO.Directory.Delete( folder, true );
		}
	}

	/// <summary>A small pass module (the engine's ui_basic.shader), as a .shader dropped into a folder would be.</summary>
	static string PassModuleText() => System.IO.File.ReadAllText( System.IO.Path.Combine( ContentFiles.FindGame().Roots.First( r => System.IO.File.Exists( System.IO.Path.Combine( r, "shaders", "sbox", "pass.slangh" ) ) ), "shaders", "ui", "ui_basic.shader" ) );

	/// <summary>
	/// A .shader written into the very root that was looked in and missed loads as soon as it's told written: the device's
	/// module lookup (looked at again at most once a second) and its source path guess don't keep the miss.
	/// </summary>
	[TestMethod]
	public void LooseShaderWrittenIntoALookedInRootLoadsAtOnce()
	{
		var folder = System.IO.Path.Combine( System.IO.Path.GetTempPath(), $"borealis-loose-written-{Guid.NewGuid():N}" );
		var shaders = System.IO.Path.Combine( folder, "shaders" );
		System.IO.Directory.CreateDirectory( shaders );
		try
		{
			using var backend = new Borealis.Backend.BackendDevice( Device );
			backend.Content.Add( folder );
			Assert.IsNull( backend.Shaders.Load( "shaders/loose_written_test.shader" ) );

			var path = System.IO.Path.Combine( shaders, "loose_written_test.shader" );
			System.IO.File.WriteAllText( path, PassModuleText() );
			backend.Shaders.FileWritten( path );
			var loaded = backend.Shaders.Load( "shaders/loose_written_test.shader" );
			Assert.IsNotNull( loaded, "loads at once, not a second later" );
			Assert.IsTrue( loaded.ModuleOnly );
		}
		finally
		{
			System.IO.Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A .shader created empty, looked for (and not a module yet), then finished: the write that finishes it is told too,
	/// and the finished shader loads, even when the writer keeps the file's time as it was.
	/// </summary>
	[TestMethod]
	public void ShaderWrittenInTwoStepsLoadsOnceFinished()
	{
		var folder = System.IO.Path.Combine( System.IO.Path.GetTempPath(), $"borealis-two-step-{Guid.NewGuid():N}" );
		var shaders = System.IO.Path.Combine( folder, "shaders" );
		System.IO.Directory.CreateDirectory( shaders );
		try
		{
			using var backend = new Borealis.Backend.BackendDevice( Device );
			backend.Content.Add( folder );
			var path = System.IO.Path.Combine( shaders, "two_step_test.shader" );
			System.IO.File.WriteAllText( path, "" );
			var time = System.IO.File.GetLastWriteTimeUtc( path );
			backend.Shaders.FileWritten( path );
			Assert.IsNull( backend.Shaders.Load( "shaders/two_step_test.shader" ), "empty: no module yet" );

			System.IO.File.WriteAllText( path, PassModuleText() );
			System.IO.File.SetLastWriteTimeUtc( path, time );
			backend.Shaders.FileWritten( path );
			Assert.IsNotNull( backend.Shaders.Load( "shaders/two_step_test.shader" ), "finished: loads" );
		}
		finally
		{
			System.IO.Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A pass module whose stage includes a header that isn't there doesn't compile; once the header is written (and told),
	/// the same stage compiles: the failure isn't kept past the write.
	/// </summary>
	[TestMethod]
	public void StageMissingAHeaderCompilesOnceItsWritten()
	{
		var folder = System.IO.Path.Combine( System.IO.Path.GetTempPath(), $"borealis-missing-header-{Guid.NewGuid():N}" );
		var shaders = System.IO.Path.Combine( folder, "shaders" );
		System.IO.Directory.CreateDirectory( shaders );
		try
		{
			using var backend = new Borealis.Backend.BackendDevice( Device );
			backend.Content.Add( folder );
			backend.Passes.CacheFolder = System.IO.Path.Combine( folder, "passes" );
			backend.Passes.CompileInBackground = false;
			var errors = new List<string>();
			backend.Passes.Error = errors.Add;

			var text = PassModuleText()
				.Replace( "#include \"sbox/pass.slangh\"", "#include \"sbox/pass.slangh\"\n#include \"missing_header_test.slangh\"", StringComparison.Ordinal )
				.Replace( "\treturn UI_CommonProcessing_Post(", "\to.vColor *= MissingHeaderTint();\n\treturn UI_CommonProcessing_Post(", StringComparison.Ordinal );
			System.IO.File.WriteAllText( System.IO.Path.Combine( shaders, "missing_header_test.shader" ), text );
			var shader = backend.Shaders.Load( "shaders/missing_header_test.shader" );
			Assert.IsNotNull( shader, "described without compiling" );
			Assert.IsFalse( backend.Shaders.Variant( shader, "Default", [] ) is { FromModule: true }, "doesn't compile without its header" );
			Assert.IsFalse( backend.Shaders.Variant( shader, "Default", [] ) is { FromModule: true }, "nor when asked again" );

			var header = System.IO.Path.Combine( shaders, "missing_header_test.slangh" );
			System.IO.File.WriteAllText( header, "float4 MissingHeaderTint() { return float4( 1, 1, 1, 1 ); }\n" );
			backend.Shaders.FileWritten( header );
			Assert.IsTrue( backend.Shaders.Variant( shader, "Default", [] ) is { FromModule: true }, $"compiles once its header is written ({string.Join( "; ", errors )})" );
		}
		finally
		{
			System.IO.Directory.Delete( folder, true );
		}
	}

	/// <summary>A shader's GPU-driven file written after it was looked for and not found is found once it's told written.</summary>
	[TestMethod]
	public void GpuDrivenFileWrittenAfterAMissIsFound()
	{
		var folder = System.IO.Path.Combine( System.IO.Path.GetTempPath(), $"borealis-gpudriven-written-{Guid.NewGuid():N}" );
		System.IO.Directory.CreateDirectory( folder );
		var compiled = System.IO.Path.Combine( folder, "gpudriven_written_test.shader_c" );
		System.IO.File.WriteAllBytes( compiled, VfxUnlit() );
		try
		{
			using var backend = new Borealis.Backend.BackendDevice( Device );
			backend.Content.Resolve = path => path.EndsWith( "gpudriven_written_test.shader_c", StringComparison.OrdinalIgnoreCase ) ? compiled : null;
			var shader = backend.Shaders.Load( "shaders/gpudriven_written_test.shader" );
			Assert.IsNotNull( shader );
			Assert.IsNull( backend.Shaders.GpuDriven( shader ) );

			var sibling = System.IO.Path.Combine( folder, "gpudriven_written_test.gpudriven.shader_c" );
			System.IO.File.WriteAllBytes( sibling, VfxUnlit() );
			Assert.IsNull( backend.Shaders.GpuDriven( shader ), "not looked for again before it's told" );
			backend.Shaders.FileWritten( sibling );
			Assert.IsNotNull( backend.Shaders.GpuDriven( shader ), "found once told" );
		}
		finally
		{
			System.IO.Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// Recompiled SLGC pass archives passed to <see cref="ShaderLibrary.Add"/> must load without throwing a VFX header
	/// mismatch, advance <see cref="ShaderLibrary.FilesGeneration"/>, deduplicate unchanged bytes, and update live
	/// materials even in editor/authoring mode (<c>UseOffline == false</c>).
	/// </summary>
	[TestMethod]
	public async Task AddSlangCompiledPassUpdatesLoadedShaderAndReloadsMaterials()
	{
		var gameContent = ContentFiles.FindGame();
		var core = gameContent.Roots.FirstOrDefault( r => System.IO.File.Exists( System.IO.Path.Combine( r, "shaders", "sbox", "pass.slangh" ) ) );
		if ( core is null ) Missing.Content( "No core shader library" );
		var game = System.IO.Path.GetDirectoryName( core );
		var shaderFolder = System.IO.Path.Combine( core, "shaders" );

		var folder = System.IO.Directory.CreateTempSubdirectory( "borealis-slang-add-pass-" ).FullName;
		try
		{
			var src = System.IO.Path.Combine( folder, "hotload_pass_test.shader" );
			var compiler = new Borealis.Slang.SlangCompiler( Borealis.Backend.EngineFolders.NativeIn( game ), [shaderFolder] )
			{
				CacheFolder = System.IO.Path.Combine( folder, "build" ),
				UseOffline = false,
			};

			async Task<byte[]> CompilePass( uint value )
			{
				System.IO.File.WriteAllText( src, $$"""
					#include "sbox/pass.slangh"
					Mode( Default );
					RWStructuredBuffer<uint> g_Output : register(u0);
					[shader("compute")]
					[numthreads(1,1,1)]
					void MainCs() { g_Output[0] = {{value}}; }
					""" );
				var log = new List<string>();
				Assert.AreEqual( Borealis.Slang.OfflineResult.Compiled,
					await Borealis.Backend.OfflineShaders.CompileArchive( compiler, src, null, shaderFolder, log.Add ),
					string.Join( "\n", log ) );
				return System.IO.File.ReadAllBytes( src + "_c" );
			}

			var v1Bytes = await CompilePass( 11 );
			var v2Bytes = await CompilePass( 22 );
			Assert.IsTrue( CompiledShaderFormat.IsSlang( v1Bytes ) );

			using var backend = new Borealis.Backend.BackendDevice( Device );
			backend.Passes.UseOffline = false;

			var gen0 = backend.Shaders.FilesGeneration;
			Assert.IsTrue( backend.Shaders.Add( "shaders/hotload_pass_test.shader", v1Bytes ), "First SLGC add should succeed." );
			Assert.IsFalse( backend.Shaders.Add( "shaders/hotload_pass_test.shader", v1Bytes ), "Identical SLGC bytes should deduplicate." );
			Assert.IsTrue( backend.Shaders.FilesGeneration > gen0, "SLGC add must advance FilesGeneration." );

			var first = backend.Shaders.Load( "shaders/hotload_pass_test.shader" );
			Assert.IsNotNull( first );
			Assert.IsTrue( backend.Passes.Has( first ), "Added SLGC pass must be backed by precompiled tables even when UseOffline is false." );
			var material = (Borealis.Backend.BackendMaterial)backend.MaterialFromShader( "shaders/hotload_pass_test.shader" );
			Assert.AreSame( first, material.Shader );
			var firstVariant = backend.Shaders.Variant( first, "Default", [] );
			Assert.IsNotNull( firstVariant?.Compute );

			var gen1 = backend.Shaders.FilesGeneration;
			Assert.IsTrue( backend.Shaders.Add( "shaders/hotload_pass_test.shader", v2Bytes ), "Updated SLGC add should succeed." );
			Assert.IsTrue( backend.Shaders.FilesGeneration > gen1 );
			Assert.AreEqual( 1, backend.ReloadMaterialsOfShader( "shaders/hotload_pass_test.shader" ) );

			var second = backend.Shaders.Load( "shaders/hotload_pass_test.shader" );
			Assert.IsNotNull( second );
			Assert.AreNotSame( first, second );
			Assert.AreSame( second, material.Shader, "Material must rebind to the newly added SLGC shader." );
			var secondVariant = backend.Shaders.Variant( second, "Default", [] );
			Assert.IsNotNull( secondVariant?.Compute );
			Assert.IsFalse( firstVariant.Compute.Bytecode.Shared.Spirv.AsSpan().SequenceEqual( secondVariant.Compute.Bytecode.Shared.Spirv ),
				"Recompiled SLGC pass must execute the updated SPIR-V." );
		}
		finally
		{
			System.IO.Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// Recompiled SLGC surface archives passed to <see cref="ShaderLibrary.Add"/> must not throw a VFX header mismatch
	/// and must invalidate cached surface programs and reload surface materials.
	/// </summary>
	[TestMethod]
	public async Task AddSlangCompiledSurfaceInvalidatesAndReloadsSurfaceMaterials()
	{
		var gameContent = ContentFiles.FindGame();
		var core = gameContent.Roots.FirstOrDefault( r => System.IO.File.Exists( System.IO.Path.Combine( r, "shaders", "sbox", "pass.slangh" ) ) );
		if ( core is null ) Missing.Content( "No core shader library" );
		var game = System.IO.Path.GetDirectoryName( core );
		var shaderFolder = System.IO.Path.Combine( core, "shaders" );

		var folder = System.IO.Directory.CreateTempSubdirectory( "borealis-slang-add-surface-" ).FullName;
		try
		{
			var shadersDir = System.IO.Directory.CreateDirectory( System.IO.Path.Combine( folder, "shaders" ) ).FullName;
			var src = System.IO.Path.Combine( shadersDir, "hotload_surface_test.shader" );
			var compiler = new Borealis.Slang.SlangCompiler( Borealis.Backend.EngineFolders.NativeIn( game ), [shaderFolder] )
			{
				CacheFolder = System.IO.Path.Combine( folder, "build" ),
				UseOffline = false,
			};

			async Task<byte[]> CompileSurface( float red )
			{
				System.IO.File.WriteAllText( src, $$"""
					import sbox.surface.v1;

					public struct HotloadSurface : ISurface
					{
						public float4 Tint = float4( {{red.ToString( System.Globalization.CultureInfo.InvariantCulture )}}, 0, 0, 1 );

						public void Evaluate( SurfaceInput i, inout SurfaceOutput o )
						{
							o.Albedo = Tint.rgb;
							o.Roughness = 0.5;
						}
					}
					""" );
				var log = new List<string>();
				Assert.AreEqual( Borealis.Slang.OfflineResult.Compiled,
					await Borealis.Backend.OfflineShaders.CompileArchive( compiler, src, null, shaderFolder, log.Add ),
					string.Join( "\n", log ) );
				return System.IO.File.ReadAllBytes( src + "_c" );
			}

			var v1Bytes = await CompileSurface( 1.0f );

			var content = ContentFiles.FindGame();
			content.Resolve = path => path.Equals( "shaders/hotload_surface_test.shader_c", StringComparison.OrdinalIgnoreCase ) ? src + "_c" : null;
			content.ResolveSource = path => path switch
			{
				var p when p.Equals( "shaders/hotload_surface_test.shader", StringComparison.OrdinalIgnoreCase ) => src,
				var p when p.Equals( "shaders/hotload_surface_test.shader_c", StringComparison.OrdinalIgnoreCase ) => src + "_c",
				_ => null,
			};

			using var backend = new Borealis.Backend.BackendDevice( Device, content );
			backend.Surfaces.UseOffline = true;
			backend.Surfaces.CompileInBackground = false;

			const string matPath = "materials/test/hotload_surface.vmat";
			backend.ReplaceMaterial( matPath, new Borealis.Source2.Materials.MaterialFile
			{
				Name = matPath,
				Shader = "shaders/hotload_surface_test.shader",
				Ints = new Dictionary<string, int>(),
				Floats = new Dictionary<string, float>(),
				Vectors = new Dictionary<string, float[]>(),
				Textures = new Dictionary<string, string>(),
				IntAttributes = new Dictionary<string, int>(),
			} );

			var loaded = backend.LoadMaterial( matPath ) as Borealis.Backend.ConvertedMaterial;
			Assert.IsNotNull( loaded );
			Assert.IsNotNull( backend.Surfaces.Compile( backend.Surfaces.ConversionFor( "shaders/hotload_surface_test.shader" ) ) );
			var hotloadsBefore = backend.Surfaces.Hotloads;

			var v2Bytes = await CompileSurface( 0.25f );
			Assert.IsTrue( backend.Shaders.Add( "shaders/hotload_surface_test.shader", v2Bytes ), "Surface SLGC add must succeed without throwing." );
			Assert.IsFalse( backend.Shaders.Add( "shaders/hotload_surface_test.shader", v2Bytes ), "Duplicate surface SLGC bytes must deduplicate." );
			Assert.IsTrue( backend.ReloadMaterialsOfShader( "shaders/hotload_surface_test.shader" ) >= 1 );
			Assert.IsTrue( backend.Surfaces.Hotloads > hotloadsBefore, "Surface program must be invalidated on recompile." );
			Device.WaitIdle();
		}
		finally
		{
			System.IO.Directory.Delete( folder, true );
		}
	}

	/// <summary>A compiled vfx shader: the test content's frozen unlit. The game's own may be a Slang compile, which loads as a module instead.</summary>
	static byte[] VfxUnlit() => ShaderFileTests.Files.Read( "shaders/unlit.shader" );

	static Vector4 Half4( byte[] pixels, int x, int y )
	{
		var i = (y * Size + x) * 8;
		return new Vector4( (float)BitConverter.ToHalf( pixels, i ), (float)BitConverter.ToHalf( pixels, i + 2 ), (float)BitConverter.ToHalf( pixels, i + 4 ), (float)BitConverter.ToHalf( pixels, i + 6 ) );
	}

	/// <summary>
	/// Draw a quad at clip-space depth 0.5 with a variant: identity transforms and view, every binding either one of
	/// these or a default.
	/// </summary>
	void Draw( ShaderLibrary library, ShaderDefaults defaults, ShaderVariant variant, TextureHandle color, TextureHandle depth )
	{
		var depthFormat = Device.InfoOf( depth ).Format;
		Format[] colors = color.IsValid ? [Device.InfoOf( color ).Format] : [];

		// Mesh: one stream with what a lit shader reads, the instance id stream, the default stream
		var vertices = new Vertex[4];
		for ( int i = 0; i < 4; i++ )
		{
			var x = (i & 1) == 0 ? -0.5f : 0.5f;
			var y = (i & 2) == 0 ? -0.5f : 0.5f;
			vertices[i] = new Vertex { Position = new Vector3( x, y, 0.5f ), Uv = new Vector2( x + 0.5f, y + 0.5f ), Normal = new Vector4( 0, 0, 1, 0 ), Tangent = new Vector4( 1, 0, 0, 1 ) };
		}

		var vertexBuffer = Device.CreateBuffer( new BufferInfo { Size = 4 * Marshal.SizeOf<Vertex>(), Usage = BufferUsage.Vertex } );
		var indexBuffer = Device.CreateBuffer( new BufferInfo { Size = 6 * 4, Usage = BufferUsage.Index } );
		var instanceBuffer = Device.CreateBuffer( new BufferInfo { Size = 4, Usage = BufferUsage.Vertex } );
		Device.WriteBuffer<Vertex>( vertexBuffer, vertices );
		Device.WriteBuffer<uint>( indexBuffer, [0, 1, 2, 2, 1, 3] );
		Device.WriteBuffer<uint>( instanceBuffer, [0] );

		// One identity transform: three rows, alpha 1, a white tint
		var transforms = Device.CreateBuffer( new BufferInfo { Size = 64, Usage = BufferUsage.Storage } );
		var entry = new float[16];
		entry[0] = entry[5] = entry[10] = entry[12] = 1;
		var bytes = MemoryMarshal.AsBytes( entry.AsSpan() ).ToArray();
		BitConverter.TryWriteBytes( bytes.AsSpan( 52 ), 0xFFFFFFu );
		Device.WriteBuffer( transforms, bytes );

		var attributes = ShaderDefaults.MapVertices( variant.VertexInputs, input => input.Semantic switch
		{
			VertexSemantic.Position => new VertexAttribute( 0, 0, VertexFormat.Float3, 0 ),
			VertexSemantic.TexCoord when input.SemanticIndex == 0 => new VertexAttribute( 0, 0, VertexFormat.Float2, 12 ),
			VertexSemantic.Normal => new VertexAttribute( 0, 0, VertexFormat.Float4, 20 ),
			VertexSemantic.Tangent => new VertexAttribute( 0, 0, VertexFormat.Float4, 36 ),
			VertexSemantic.TexCoord when input.SemanticIndex == 13 => new VertexAttribute( 0, 1, VertexFormat.UInt, 0 ),
			_ => null,
		}, defaultBuffer: 2 );

		VertexBufferLayout[] streams = [new( Marshal.SizeOf<Vertex>() ), new( 4, VertexStepRate.Instance ), new( 0 )];
		var pipeline = Device.CreateGraphicsPipeline( variant.PipelineInfo( streams, attributes, colors, depthFormat, 1, false, null ) );

		Device.SetBindlessBuffer( ShaderAbi.BindlessPipelineTextures, defaults.Storage );
		Device.SetBindlessBuffer( ShaderAbi.BindlessVertexCache, defaults.Storage );

		var list = Device.BeginCommandList( QueueType.Graphics, variant.ToString() );
		if ( color.IsValid ) list.Barrier( TextureBarrier.Transition( color, ImageLayout.Undefined, ImageLayout.ColorTarget, PipelineStage.TopOfPipe, MemoryAccess.None, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite ) );
		list.Barrier( TextureBarrier.Transition( depth, ImageLayout.Undefined, ImageLayout.DepthTarget, PipelineStage.TopOfPipe, MemoryAccess.None, PipelineStage.EarlyFragmentTests | PipelineStage.LateFragmentTests, MemoryAccess.DepthTargetWrite ) );

		// Constants: the view's matrices identity, so the quad's positions are clip space
		var view = new byte[1088];
		var identity = ShaderDefaults.Floats( Matrix4x4.Identity );
		var viewLayout = variant.Vertex.Program.ConstantBuffers.Single( c => c.Name == "PerViewConstantBuffer_t" );
		foreach ( var name in new[] { "g_matWorldToProjection", "g_matWorldToView", "g_matViewToProjection", "g_matProjectionToWorld" } ) ShaderDefaults.Write( viewLayout, view, name, identity );
		var viewUpload = list.AllocateUpload( view.Length, Device.Capabilities.UniformAlignment );
		view.CopyTo( viewUpload.Data );

		list.BeginRendering( color.IsValid ? [ColorTarget.Of( color, new Vector4( 1, 0, 1, 1 ) )] : [], new DepthTarget { Texture = depth, Load = LoadOp.Clear, Store = StoreOp.Store, ClearDepth = 0 } );
		list.SetViewport( 0, 0, Size, Size );
		list.SetScissor( 0, 0, Size, Size );
		list.SetPipeline( pipeline );
		if ( variant.State.StencilTest && depthFormat.HasStencil() ) list.SetStencilReference( (byte)variant.State.StencilReference );

		for ( int set = 0; set < variant.Sets.Length; set++ )
		{
			if ( !variant.Sets[set].IsValid ) continue;
			var bindings = new List<Binding>();
			foreach ( var resource in variant.Resources.Where( r => r.Set == set ) )
			{
				var stage = set == ShaderAbi.FragmentSet ? variant.Pixel : variant.Vertex;
				switch ( resource.Kind )
				{
					case ShaderResourceKind.MaterialConstants:
						var material = list.AllocateUpload( stage.MaterialBuffer.Size, Device.Capabilities.UniformAlignment );
						stage.WriteMaterialConstants( material.Data[..stage.MaterialBuffer.Size] );
						bindings.Add( Binding.Uniform( resource.Binding, material.Buffer, material.Offset, stage.MaterialBuffer.Size ) );
						break;
					case ShaderResourceKind.ConstantBuffer when resource.Name == "PerViewConstantBuffer_t":
						bindings.Add( Binding.Uniform( resource.Binding, viewUpload.Buffer, viewUpload.Offset, view.Length ) );
						break;
					case ShaderResourceKind.Buffer when resource.Name == "g_TransformBuffer":
						bindings.Add( Binding.Storage( resource.Binding, transforms ) );
						break;
					default:
						bindings.Add( defaults.For( resource ) );
						break;
				}
			}

			list.SetBindings( set, variant.Sets[set], bindings.ToArray() );
		}

		list.SetVertexBuffer( 0, vertexBuffer );
		list.SetVertexBuffer( 1, instanceBuffer );
		list.SetVertexBuffer( 2, defaults.VertexDefaults );
		list.SetIndexBuffer( indexBuffer, IndexFormat.UInt32 );
		list.DrawIndexed( 6 );
		list.EndRendering();
		Device.Wait( Device.Submit( list ) );

		Device.Destroy( pipeline );
		Device.Destroy( vertexBuffer );
		Device.Destroy( indexBuffer );
		Device.Destroy( instanceBuffer );
		Device.Destroy( transforms );
	}
}
