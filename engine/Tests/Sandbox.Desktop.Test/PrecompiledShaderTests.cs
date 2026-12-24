using Borealis.ShaderRuntime;
using Borealis.Shaders;
using Borealis.Vulkan;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace DesktopTests;

[TestClass]
public class PrecompiledShaderTests
{
	static readonly byte[] CompilerPayload = "SLGC compiler payload retained verbatim"u8.ToArray();

	[TestMethod]
	public void CookedShaderStoresCompleteRuntimeStateWithoutCompilerPayload()
	{
		var original = Fixture();
		var bytes = PrecompiledShaderArchive.Write( original );
		Assert.AreEqual( 0x43474C53u, BinaryPrimitives.ReadUInt32LittleEndian( bytes ) );
		Assert.AreEqual( PrecompiledShaderArchive.Version, BinaryPrimitives.ReadInt32LittleEndian( bytes.AsSpan( 4 ) ) );
		Assert.AreEqual( bytes.Length - RuntimeOffset( bytes ), BinaryPrimitives.ReadInt64LittleEndian( bytes.AsSpan( RuntimeHeader( bytes ) ) ) );
		Assert.AreEqual( -1, bytes.AsSpan().IndexOf( CompilerPayload ), "Compiler cache data must not be shipped." );
		CollectionAssert.AreEqual( bytes, PrecompiledShaderArchive.Write( original ), "Cooking must be deterministic." );
		var shader = PrecompiledShaderArchive.Read( bytes );
		Assert.AreEqual( "test", shader.Name );
		Assert.AreEqual( "Forward", shader.Modes.Single().Name );
		Assert.AreEqual( ("S_MODE", 1), shader.Modes[0].Settings.Single() );
		Assert.IsTrue( shader.BoolAttributes["translucent"] );
		CollectionAssert.AreEqual( original.BindingNames, shader.BindingNames );
		var program = shader.Programs.Single();
		var stage = program.Variants[0].Stage;
		var other = program.Variants[2].Stage;
		Assert.AreNotSame( stage, other );
		Assert.AreSame( stage.Resources, other.Resources );
		Assert.AreSame( stage.GlobalMembers, other.GlobalMembers );
		Assert.AreSame( stage.ConstantBuffers, other.ConstantBuffers );
		Assert.AreSame( stage.GlobalMembers[0].Variable, stage.Resources[0].Variable );
		Assert.AreSame( program.Variants[0].Specializations, program.Variants[1].Specializations );
		Assert.AreSame( stage, program.Variants[1].Stage, "Normalized aliases share their ready stage." );
		Assert.AreSame( stage.Spirv, program.Variants[2].Stage.Spirv, "Different device variants can share their SPIR-V blob." );
		Assert.AreEqual( (3, 2, 128), stage.Globals );
		Assert.AreEqual( (4, 2, 1), stage.ThreadGroupSize );
		CollectionAssert.AreEqual( new byte[] { 1, 2 }, stage.AttributeMap );
		Assert.AreEqual( new PrimitiveExpansion( ExpandedPrimitive.Points, 4, PrimitiveTopology.TriangleStrip ), stage.Expansion );
		Assert.AreEqual( new SpecializationConstant( 7, 3 ), stage.Constants.Single() );
		Assert.AreEqual( new SpecializationConstant( 8, 0 ), stage.GenericConstants.Single() );
		Assert.AreEqual( (2, 3), (stage.Resources[0].Set, stage.Resources[0].Binding) );
		Assert.AreEqual( "counter", stage.Resources[0].CounterOf );
		Assert.AreEqual( SamplerInfo.Linear( AddressMode.Clamp, 8 ), stage.Resources[0].Sampler.Value );
		var variable = stage.GlobalMembers.Single().Variable;
		Assert.AreEqual( 24, stage.GlobalMembers.Single().Offset );
		Assert.AreEqual( "Tint", variable.Attribute );
		Assert.AreEqual( VariableSource.Attribute, variable.Source );
		Assert.AreEqual( 5, variable.SourceIndex );
		Assert.AreEqual( VariableType.Float4, variable.Type );
		Assert.AreEqual( RegisterType.Float4, variable.Register );
		Assert.AreEqual( 4, variable.RegisterElements );
		Assert.AreEqual( 17, variable.RenderStateId );
		Assert.AreEqual( "white", variable.DefaultTexture );
		CollectionAssert.AreEqual( new[] { 1, 2 }, variable.IntDefault );
		CollectionAssert.AreEqual( new[] { 0.25f, 0.5f }, variable.FloatDefault );
		Assert.AreEqual( "Color", variable.UiGroup );
		Assert.AreEqual( 2, variable.UiType );
		Assert.AreEqual( 0.1f, variable.UiStep );
		CollectionAssert.AreEqual( new[] { -1 }, variable.IntMin );
		CollectionAssert.AreEqual( new[] { 1 }, variable.IntMax );
		CollectionAssert.AreEqual( new[] { -0.5f }, variable.FloatMin );
		CollectionAssert.AreEqual( new[] { 0.5f }, variable.FloatMax );
		Assert.AreEqual( "_color", variable.TextureEnding );
		CollectionAssert.AreEqual( new byte[] { 3, 4 }, variable.Expression );
		Assert.AreEqual( ("Color", 0, 4, 1, 1), stage.ConstantBuffers[0].Members.Single() );
		Assert.AreEqual( 9, stage.RenderStates.Single().State );
		Assert.AreEqual( 48, stage.RecordTextures.Single().Offset );
		Assert.AreEqual( new RuntimeSpecialization( "TintMode", 7, 3 ), program.Variants[0].Specializations.Single() );
	}

	[TestMethod]
	public void SurfacePassesShareSpirvWithModuleStagesWithoutShippingSource()
	{
		var module = Fixture();
		var spirv = module.Programs[0].Variants[0].Stage.Spirv;
		var vertex = new Borealis.Slang.CompiledStage { Stage = Borealis.Slang.StageKind.Vertex, Entry = "MainVs", Spirv = spirv, Bindings = [], Inputs = [] };
		var bytes = PrecompiledShaderArchive.Write( new RuntimeShader
		{
			Programs = module.Programs,
			Features = module.Features,
			Surface = new Borealis.Slang.CompiledShader
			{
				Name = "Surface",
				Generated = "do not ship generated source",
				Hooks = Borealis.Slang.SurfaceHooks.Displaces,
				Material = new() { Type = "Surface", Size = 16, Fields = [] },
				Passes = new Dictionary<string, Borealis.Slang.CompiledPass>
				{
					["Forward"] = new() { Name = "Forward", Vertex = vertex },
					["Depth"] = new() { Name = "Depth", Vertex = vertex }
				}
			}
		} );
		var shader = PrecompiledShaderArchive.Read( bytes );
		Assert.AreEqual( "Surface", shader.Surface.Name );
		Assert.IsNull( shader.Surface.Generated );
		Assert.AreEqual( Borealis.Slang.SurfaceHooks.Displaces, shader.Surface.Hooks );
		Assert.AreSame( shader.Surface.Pass( "Forward" ).Vertex, shader.Surface.Pass( "Depth" ).Vertex );
		Assert.AreSame( shader.Programs[0].Variants[0].Stage.Spirv, shader.Surface.Pass( "Depth" ).Vertex.Spirv );
		Assert.AreEqual( -1, bytes.AsSpan().IndexOf( "do not ship generated source"u8 ) );
		var occurrences = 0;
		for ( int offset = 0; offset <= bytes.Length - spirv.Length; offset++ )
			if ( bytes.AsSpan( offset, spirv.Length ).SequenceEqual( spirv ) ) occurrences++;
		Assert.AreEqual( 1, occurrences );
	}

	[TestMethod]
	public void SharedSpirvIsStoredOnlyOnceAndTrailingOrPrefixedPayloadsAreRejected()
	{
		var fixture = Fixture();
		var bytes = PrecompiledShaderArchive.Write( fixture );
		var spirv = fixture.Programs[0].Variants[0].Stage.Spirv;
		var occurrences = 0;
		for ( int offset = 0; offset <= bytes.Length - spirv.Length; offset++ )
			if ( bytes.AsSpan( offset, spirv.Length ).SequenceEqual( spirv ) ) occurrences++;
		Assert.AreEqual( 1, occurrences, "Variant aliases and differing stage metadata share one SPIR-V blob." );
		Assert.ThrowsException<InvalidDataException>( () => PrecompiledShaderArchive.Read( [.. bytes, .. bytes] ) );
		Assert.ThrowsException<ShaderVersionException>( () => PrecompiledShaderArchive.Read( [.. CompilerPayload, .. bytes] ) );
	}

	[TestMethod]
	public void MissingCorruptAndIncompatibleShadersFailExplicitly()
	{
		Fails( CompilerPayload, "version" );
		var bytes = PrecompiledShaderArchive.Write( Fixture() );
		Fails( bytes[..^1], "length" );
		var corrupt = bytes.ToArray();
		corrupt[RuntimeOffset( corrupt ) + 4] ^= 1;
		Fails( corrupt, "integrity" );
		corrupt = bytes.ToArray();
		BinaryPrimitives.WriteInt32LittleEndian( corrupt.AsSpan( 4 ), PrecompiledShaderArchive.Version + 1 );
		Fails( corrupt, "version" );
		corrupt = bytes.ToArray();
		BinaryPrimitives.WriteInt64LittleEndian( corrupt.AsSpan( RuntimeHeader( corrupt ) ), long.MaxValue );
		Fails( corrupt, "length" );
		corrupt = bytes.ToArray();
		BinaryPrimitives.WriteInt32LittleEndian( corrupt.AsSpan( RuntimeOffset( corrupt ) ), ShaderFile.AbiVersion + 1 );
		Fails( corrupt, "integrity" );
		SHA256.HashData( corrupt.AsSpan( RuntimeOffset( corrupt ) ) ).CopyTo( corrupt.AsSpan( RuntimeHeader( corrupt ) + 8, 32 ) );
		Fails( corrupt, "ABI" );

		static void Fails( byte[] bytes, string reason )
		{
			Check( () => PrecompiledShaderArchive.Read( bytes, "fixture.shader_c" ), reason );
			using var stream = new MemoryStream( bytes );
			Check( () => PrecompiledShaderArchive.Read( stream, "fixture.shader_c" ), reason );
		}

		static void Check( Action read, string reason )
		{
			try { read(); Assert.Fail( "Invalid archive was accepted." ); }
			catch ( Exception ex ) when ( ex is InvalidDataException or ShaderVersionException )
			{
				StringAssert.Contains( ex.Message, "fixture.shader_c" );
				StringAssert.Contains( ex.Message, reason );
				StringAssert.Contains( ex.Message, "Rebuild" );
			}
		}
	}

	static int RuntimeHeader( byte[] bytes ) => 16 + BinaryPrimitives.ReadInt32LittleEndian( bytes.AsSpan( 12 ) );
	static int RuntimeOffset( byte[] bytes ) => RuntimeHeader( bytes ) + 40;

	[TestMethod]
	public void RuntimeSeeksPastEmbeddedSourceWithoutReadingOrHashingIt()
	{
		var bytes = PrecompiledShaderArchive.Write( Fixture(), new ShaderSourceBundle
		{
			ApiLevel = 1,
			Files = [("test.shader", "archival source for future recompilation"), ("local/header.slangh", "local include")]
		} );
		using var stream = new SourceGuardStream( bytes, 16, RuntimeHeader( bytes ) );
		Assert.AreEqual( "test", PrecompiledShaderArchive.Read( stream ).Name );
		Assert.IsTrue( stream.SourceWasSkipped );
		// Corrupt source must not affect current executable data: only an explicit recovery reads its digest.
		bytes[bytes.AsSpan().IndexOf( "archival source"u8 )] ^= 1;
		Assert.AreEqual( "test", PrecompiledShaderArchive.Read( bytes ).Name );
	}

	[TestMethod]
	public void DesktopRejectsOutdatedShadersEvenWhenTheyCarrySource()
	{
		var bytes = PrecompiledShaderArchive.Write( Fixture(), new ShaderSourceBundle { ApiLevel = 1, Files = [("test.shader", "source")] } );
		BinaryPrimitives.WriteInt32LittleEndian( bytes.AsSpan( 4 ), PrecompiledShaderArchive.Version + 1 );
		var path = System.IO.Path.Combine( System.IO.Path.GetTempPath(), $"sbox-old-shader-{Guid.NewGuid():N}.shader_c" );
		try
		{
			File.WriteAllBytes( path, bytes );
			Assert.ThrowsException<ShaderVersionException>( () => new PrecompiledShaderModules().Describe( path ) );
		}
		finally { File.Delete( path ); }
	}

	sealed class SourceGuardStream( byte[] bytes, int sourceStart, int sourceEnd ) : MemoryStream( bytes, writable: false )
	{
		public bool SourceWasSkipped { get; private set; }
		void Check( int count )
		{
			if ( Position < sourceEnd && Position + count > sourceStart ) Assert.Fail( "Runtime touched embedded source." );
		}
		public override int Read( Span<byte> buffer ) { Check( buffer.Length ); return base.Read( buffer ); }
		public override int Read( byte[] buffer, int offset, int count ) { Check( count ); return base.Read( buffer, offset, count ); }
		public override int ReadByte() { Check( 1 ); return base.ReadByte(); }
		public override long Seek( long offset, SeekOrigin origin )
		{
			var before = Position;
			var after = base.Seek( offset, origin );
			SourceWasSkipped |= before == sourceStart && after == sourceEnd;
			return after;
		}
	}

	[TestMethod]
	public void SourceFreeLookupSelectsDeviceVariantsAndPreservesSpecializationBits()
	{
		using var file = new ArchiveFile( Fixture() );
		Assert.IsTrue( PrecompiledShaderArchive.IsCompiled( file.Path ) );
		var modules = new PrecompiledShaderModules();
		var shader = modules.Describe( file.Path );
		Assert.IsTrue( modules.Has( shader ) );
		Assert.AreSame( shader, modules.Describe( file.Path ) );
		var normal = modules.Compile( shader, shader.Modes[0], [1], _ => 0, _ => -1 );
		Assert.AreEqual( "waves", normal.Vertex.Name );
		Assert.AreEqual( uint.MaxValue, normal.Vertex.Constants.Single().Value );
		var alias = modules.Compile( shader, shader.Modes[0], [1], _ => 999, _ => -1 );
		Assert.AreSame( normal.Vertex.Spirv, alias.Vertex.Spirv );
		Assert.AreEqual( normal.Key, alias.Key, "Aliases of the same normalized variant must reuse pipelines." );
		var defaults = modules.Compile( shader, shader.Modes[0], [], null, null );
		Assert.AreEqual( 3u, defaults.Vertex.Constants.Single().Value );
		Assert.AreNotEqual( normal.Key, defaults.Key );
		var noWaves = new PrecompiledShaderModules( vertexWaveOps: false );
		var fallbackShader = noWaves.Describe( file.Path );
		var fallback = noWaves.Compile( fallbackShader, fallbackShader.Modes[0], [1], null, null );
		Assert.AreEqual( "no waves", fallback.Vertex.Name );
		Assert.AreNotEqual( defaults.Key, fallback.Key );
		CollectionAssert.AreEquivalent( new[] { "Tint", "TintMode" }, modules.BindingNames( shader ).ToArray() );
		Assert.IsTrue( shader.ModuleAttribute( "translucent" ) == true );
		Assert.IsTrue( shader.ModuleAttribute( "TRANSLUCENT" ) == true );
	}

	[TestMethod]
	public void ModeSettingsSelectRenderStateOnlyPixelStages()
	{
		var opaque = new ShaderVariable { Name = "DepthWrite", Source = VariableSource.RenderStateLiteral, IntDefault = [1], FloatDefault = [1] };
		using var file = new ArchiveFile( new RuntimeShader
		{
			Modes = [new() { Name = "Forward", Settings = [("S_MODE_DEPTH", 0)] }, new() { Name = "Depth", Settings = [("S_MODE_DEPTH", 1)] }],
			Programs = [new RuntimeProgram
			{
				Type = ShaderProgramType.Pixel,
				LookupCombos = [new() { Name = "S_MODE_DEPTH", Min = 0, Max = 1, Static = true }],
				Variants = [new() { Values = [0], Stage = null }, new() { Values = [1], Stage = new() { Type = ShaderProgramType.Pixel, RenderStates = [(14, opaque)] } }]
			}]
		} );
		var modules = new PrecompiledShaderModules();
		var shader = modules.Describe( file.Path );
		Assert.IsNull( modules.Compile( shader, shader.Modes[0], [], null, null ).Pixel );
		var depth = modules.Compile( shader, shader.Modes[1], [], null, null ).Pixel;
		Assert.IsNull( depth.Spirv );
		Assert.AreEqual( 14, depth.RenderStates.Single().State );
		Assert.AreSame( depth.RenderStates, modules.PixelRenderStates( shader, shader.Modes[1], [] ) );
	}

	[TestMethod]
	public void MissingVariantFailsInsteadOfCompilingOrUsingWrongFeature()
	{
		using var file = new ArchiveFile( Fixture() );
		var modules = new PrecompiledShaderModules();
		var shader = modules.Describe( file.Path );
		try { modules.Compile( shader, shader.Modes[0], [2], null, null ); Assert.Fail( "Missing variant was accepted." ); }
		catch ( InvalidDataException ex )
		{
			StringAssert.Contains( ex.Message, "F_STYLE=2" );
			StringAssert.Contains( ex.Message, "no Vertex variant" );
		}
	}

	[TestMethod]
	public void StreamedArchiveOwnsItsBytesAcrossWindowBoundaries()
	{
		// Both the SPIR-V and a shared variable exceed the reader's 64 KiB window.
		var spirv = new byte[200_000];
		BinaryPrimitives.WriteUInt32LittleEndian( spirv, 0x07230203 );
		var fixture = Fixture( spirv, new byte[100_000] );
		fixture.Programs[0].Variants[2].Stage.AttributeMap[1] = 3;
		var bytes = PrecompiledShaderArchive.Write( fixture );
		using var stream = new TrickleStream( bytes );
		var streamed = PrecompiledShaderArchive.Read( stream );
		var fromMemory = PrecompiledShaderArchive.Read( bytes );
		System.Array.Clear( bytes );

		var variants = streamed.Programs[0].Variants;
		Assert.AreSame( variants[0].Stage.GlobalMembers, variants[2].Stage.GlobalMembers );
		Assert.AreEqual( 2, variants[0].Stage.AttributeMap[1] );
		Assert.AreEqual( 3, variants[2].Stage.AttributeMap[1] );
		var expected = PrecompiledShaderArchive.Write( fixture );
		CollectionAssert.AreEqual( expected, PrecompiledShaderArchive.Write( streamed ) );
		CollectionAssert.AreEqual( expected, PrecompiledShaderArchive.Write( fromMemory ) );
	}

	sealed class TrickleStream( byte[] bytes ) : MemoryStream( bytes, writable: false )
	{
		public override int Read( Span<byte> buffer ) => base.Read( buffer[..Math.Min( buffer.Length, 7 )] );
		public override int Read( byte[] buffer, int offset, int count ) => base.Read( buffer, offset, Math.Min( count, 7 ) );
	}

	[TestMethod]
	public void LookupWithManyInputsFindsItsVariant()
	{
		var combos = Enumerable.Range( 0, 80 ).Select( i => new RuntimeLookupCombo { Name = $"D_{i}", Max = 1 } ).ToArray();
		var values = Enumerable.Range( 0, combos.Length ).Select( i => i % 2 ).ToArray();
		var stage = Fixture().Programs[0].Variants[0].Stage;
		using var file = new ArchiveFile( new RuntimeShader
		{
			Modes = [new() { Name = "Forward", Settings = [] }],
			Programs = [new() { Type = ShaderProgramType.Vertex, LookupCombos = combos, Variants = [new() { Values = values, Stage = stage }] }]
		} );
		var modules = new PrecompiledShaderModules();
		var shader = modules.Describe( file.Path );
		Assert.AreEqual( stage.Name, modules.Compile( shader, shader.Modes[0], [], name => int.Parse( name[2..] ) % 2, null ).Vertex.Name );
		var ex = Assert.ThrowsException<InvalidDataException>( () => modules.Compile( shader, shader.Modes[0], [], _ => 1, null ) );
		StringAssert.Contains( ex.Message, "D_0=1, D_1=1" );
	}

	static RuntimeShader Fixture( byte[] spirv = null, byte[] expression = null )
	{
		var variable = new ShaderVariable
		{
			Name = "g_vTint",
			Attribute = "Tint",
			Source = VariableSource.Attribute,
			SourceIndex = 5,
			Type = VariableType.Float4,
			Register = RegisterType.Float4,
			RegisterElements = 4,
			RenderStateId = 17,
			DefaultTexture = "white",
			IntDefault = [1, 2],
			FloatDefault = [0.25f, 0.5f],
			UiGroup = "Color",
			UiType = 2,
			UiStep = 0.1f,
			IntMin = [-1],
			IntMax = [1],
			FloatMin = [-0.5f],
			FloatMax = [0.5f],
			TextureEnding = "_color",
			Expression = expression ?? [3, 4]
		};
		spirv ??= [3, 2, 35, 7, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0];
		ModuleStage Stage( string name ) => new()
		{
			Type = ShaderProgramType.Vertex,
			Name = name,
			Spirv = spirv,
			AttributeMap = [1, 2],
			ThreadGroupSize = (4, 2, 1),
			Constants = [new( 7, 3 )],
			GenericConstants = [new( 8, 0 )],
			Resources = [new( 2, 3, variable, SamplerInfo.Linear( AddressMode.Clamp, 8 ), "counter" )],
			Globals = (3, 2, 128),
			GlobalMembers = [(variable, 24)],
			ConstantBuffers = [new() { Name = "View", Size = 64, Members = [("Color", 0, 4, 1, 1)] }],
			RenderStates = [(9, variable)],
			Expansion = new( ExpandedPrimitive.Points, 4, PrimitiveTopology.TriangleStrip ),
			RecordTextures = [(variable, 48)]
		};
		var waves = Stage( "waves" );
		var noWaves = Stage( "no waves" );
		return new RuntimeShader
		{
			Name = "test",
			Modes = [new() { Name = "Forward", Fallback = "", Settings = [("S_MODE", 1)] }],
			Features = [new() { Name = "F_STYLE", Min = 1, Max = 2, FeatureIndex = 0, Strings = ["First", "Second"] }],
			BindingNames = ["Tint", "TintMode"],
			BoolAttributes = new Dictionary<string, bool> { ["translucent"] = true },
			Programs = [new RuntimeProgram
			{
				Type = ShaderProgramType.Vertex,
				LookupCombos = [new() { Name = "S_MODE", Min = 0, Max = 1, Static = true }, new() { Name = "F_STYLE", Min = 0, Max = 2, Static = true, Feature = "F_STYLE" }, new() { Name = "D_ON", Min = 0, Max = 1 }, new() { Name = "BOREALIS_NO_VERTEX_WAVES", Min = 0, Max = 1 }],
				Variants = [
					new() { Values = [1, 1, 0, 0], Stage = waves, Specializations = [new( "TintMode", 7, 3 )] },
					new() { Values = [1, 1, 1, 0], Stage = waves, Specializations = [new( "TintMode", 7, 3 )] },
					new() { Values = [1, 1, 0, 1], Stage = noWaves, Specializations = [new( "TintMode", 7, 3 )] }
				]
			}]
		};
	}

	sealed class ArchiveFile : IDisposable
	{
		public string Path { get; } = System.IO.Path.Combine( System.IO.Path.GetTempPath(), $"sbox-shader-{Guid.NewGuid():N}.shader_c" );
		public ArchiveFile( RuntimeShader shader ) => File.WriteAllBytes( Path, PrecompiledShaderArchive.Write( shader ) );
		public void Dispose() => File.Delete( Path );
	}
}
