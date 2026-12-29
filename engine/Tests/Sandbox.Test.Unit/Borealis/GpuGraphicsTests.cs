using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Shaders;
using Sandbox.Rendering;
using System;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

namespace BorealisTests;

/// <summary>
/// What <see cref="BorealisVulkanRenderBackend"/> works out on the CPU for draws from engine buffers and models: vertex types'
/// stream layouts, instance transforms, and where a model's indices go.
/// </summary>
[TestClass]
public class GpuGraphicsTests
{
#pragma warning disable CS0649 // laid out, never set
	struct LineVertex
	{
		[VertexLayout.Position] public Vector3 Position;
		[VertexLayout.Normal] public Vector3 Normal;
		[VertexLayout.Tangent] public Vector3 Tangent;
		[VertexLayout.Color] public Color Color;
		[VertexLayout.TexCoord] public Vector2 TextureCoord;
	}

	struct NumberedVertex
	{
		[VertexLayout.Position] public Vector3 Position;
		[VertexLayout.TexCoord( 3 )] public uint Id;
		[VertexLayout.TexCoord] public int Group;
		[VertexLayout.TexCoord] public Color32 Tint;
		[VertexLayout.BlendIndices] public byte Bone;
	}
#pragma warning restore CS0649

	/// <summary>
	/// A vertex type's fields in order, packed, by their attributes' semantics; unnumbered ones take the first free index;
	/// the type's size apart, as native's layout of it.
	/// </summary>
	[TestMethod]
	public void VertexTypesLayOutAsNativeDoes()
	{
		var line = BorealisVulkanRenderBackend.LayoutOf( typeof( LineVertex ) );
		Assert.AreEqual( 60, line.Stride );
		CollectionAssert.AreEqual( new[]
		{
			new VertexField( VertexSemantic.Position, 0, VertexFormat.Float3, 0 ),
			new VertexField( VertexSemantic.Normal, 0, VertexFormat.Float3, 12 ),
			new VertexField( VertexSemantic.Tangent, 0, VertexFormat.Float3, 24 ),
			new VertexField( VertexSemantic.Color, 0, VertexFormat.Float4, 36 ),
			new VertexField( VertexSemantic.TexCoord, 0, VertexFormat.Float2, 52 ),
		}, line.Fields.ToArray() );

		var numbered = BorealisVulkanRenderBackend.LayoutOf( typeof( NumberedVertex ) );
		CollectionAssert.AreEqual( new[]
		{
			new VertexField( VertexSemantic.Position, 0, VertexFormat.Float3, 0 ),
			new VertexField( VertexSemantic.TexCoord, 3, VertexFormat.UInt, 12 ),
			new VertexField( VertexSemantic.TexCoord, 0, VertexFormat.Int, 16 ),
			new VertexField( VertexSemantic.TexCoord, 1, VertexFormat.UByte4Norm, 20 ),
			new VertexField( VertexSemantic.BlendIndices, 0, VertexFormat.UByte, 24 ),
		}, numbered.Fields.ToArray() );

		Assert.AreSame( line, BorealisVulkanRenderBackend.LayoutOf( typeof( LineVertex ) ), "one layout object per type, which pipelines are cached by" );
		Assert.AreSame( VertexStreamLayout.EngineVertex, BorealisVulkanRenderBackend.LayoutOf( typeof( Vertex ) ) );
	}

	[TestMethod]
	public void VertexTypesUnload()
	{
		var type = LayOutCollectibleType();
		for ( int i = 0; type.IsAlive && i < 12; i++ )
		{
			GC.Collect();
			GC.WaitForPendingFinalizers();
		}

		Assert.IsFalse( type.IsAlive );
	}

	[MethodImpl( MethodImplOptions.NoInlining )]
	static WeakReference LayOutCollectibleType()
	{
		var assembly = AssemblyBuilder.DefineDynamicAssembly( new AssemblyName( "VertexGame" ), AssemblyBuilderAccess.RunAndCollect );
		var builder = assembly.DefineDynamicModule( "Game" ).DefineType( "GameVertex", TypeAttributes.Sealed | TypeAttributes.SequentialLayout, typeof( ValueType ) );
		builder.DefineField( "Position", typeof( Vector3 ), FieldAttributes.Public )
			.SetCustomAttribute( new CustomAttributeBuilder( typeof( VertexLayout.Position ).GetConstructor( Type.EmptyTypes ), [] ) );

		var type = builder.CreateType();
		VertexLayout.FieldsOf( type );
		BorealisVulkanRenderBackend.LayoutOf( type );
		return new WeakReference( type );
	}

	/// <summary>An instance's transform entry matches <see cref="GpuInstanceTransform.From"/>, which goes through matrices.</summary>
	[TestMethod]
	public void InstanceTransformsMatchTheMatrixPath()
	{
		var random = new Random( 7 );
		float R( float range ) => (float)(random.NextDouble() * 2 - 1) * range;
		for ( int i = 0; i < 64; i++ )
		{
			var transform = new Transform( new Vector3( R( 500 ), R( 500 ), R( 500 ) ), Rotation.From( R( 180 ), R( 180 ), R( 180 ) ), new Vector3( 0.1f + MathF.Abs( R( 3 ) ), 0.1f + MathF.Abs( R( 3 ) ), 0.1f + MathF.Abs( R( 3 ) ) ) );
			var expected = GpuInstanceTransform.From( transform );
			var actual = BorealisVulkanRenderBackend.InstanceTransform( transform );
			foreach ( var (e, a, row) in new[] { (expected.Row0, actual.Row0, 0), (expected.Row1, actual.Row1, 1), (expected.Row2, actual.Row2, 2) } )
			{
				float[] want = [e.x, e.y, e.z, e.w], got = [a.x, a.y, a.z, a.w];
				for ( int c = 0; c < 4; c++ )
					Assert.AreEqual( want[c], got[c], 1e-3f * MathF.Max( 1, MathF.Abs( want[c] ) ), $"transform {i} row {row} column {c}" );
			}

			Assert.AreEqual( expected.Alpha, actual.Alpha );
			Assert.AreEqual( expected.Tint, actual.Tint );
		}
	}

	/// <summary>
	/// A model's draws sit in its index buffer at native's first index or after the draw before, so binding each from the
	/// difference keeps native's first index: draws sharing one index buffer keep their places, draws each starting at 0 pack.
	/// </summary>
	[TestMethod]
	public void ModelIndicesKeepNativesFirstIndex()
	{
		var end = 0;
		Assert.AreEqual( 0, BorealisVulkanRenderBackend.PlaceIndices( ref end, 0, 30 ) );
		Assert.AreEqual( 30, BorealisVulkanRenderBackend.PlaceIndices( ref end, 30, 12 ) );
		Assert.AreEqual( 60, BorealisVulkanRenderBackend.PlaceIndices( ref end, 60, 6 ) );
		Assert.AreEqual( 66, BorealisVulkanRenderBackend.PlaceIndices( ref end, 0, 6 ) );
		Assert.AreEqual( 72, end );
	}

	/// <summary>
	/// <c>Graphics.CopyTexture</c> refuses mips that match in width and height but not in volume depth, where it's called
	/// rather than when a recorded copy reaches the device: a volume's mip moves its depth at that mip, anything else one slice.
	/// </summary>
	[TestMethod]
	public void CopiesCompareVolumeDepthsAtTheirMips()
	{
		Assert.AreEqual( 4, Sandbox.Graphics.CopyDepth( true, 8, 1 ), "8 deep at mip 1" );
		Assert.AreEqual( Sandbox.Graphics.CopyDepth( true, 4, 0 ), Sandbox.Graphics.CopyDepth( true, 8, 1 ), "mip 0 of 4x4x4 and mip 1 of 8x8x8 match" );
		Assert.AreNotEqual( Sandbox.Graphics.CopyDepth( true, 2, 0 ), Sandbox.Graphics.CopyDepth( true, 8, 1 ), "4x4x2 and mip 1 of 8x8x8 don't" );
		Assert.AreEqual( 1, Sandbox.Graphics.CopyDepth( true, 3, 5 ), "at least one slice" );
		Assert.AreEqual( 1, Sandbox.Graphics.CopyDepth( false, 6, 0 ), "an array or cube copies one slice per layer" );
	}

	/// <summary>
	/// What <c>Graphics.CopyTexture</c> compares, read from textures' descriptions: a volume's depth at the mip (8x8x8 at
	/// mip 1 is 4x4x4's mip 0, not 4x4x2's), and one slice for an array, whatever its slice count.
	/// </summary>
	[TestMethod]
	public void CopyDepthsComeFromTheDescription()
	{
		static NativeEngine.CTextureDesc Desc( int size, int depth, NativeEngine.RuntimeTextureSpecificationFlags flags ) => new()
		{
			m_nWidth = (short)size,
			m_nHeight = (short)size,
			m_nDepth = (short)depth,
			m_nNumMipLevels = 2,
			m_nImageFormat = ImageFormat.RGBA8888,
			m_nFlags = flags,
		};

		const NativeEngine.RuntimeTextureSpecificationFlags Volume = NativeEngine.RuntimeTextureSpecificationFlags.TSPEC_VOLUME_TEXTURE;
		Assert.AreEqual( 4, Sandbox.Graphics.CopyDepth( Desc( 8, 8, Volume ), 1 ), "8x8x8 at mip 1" );
		Assert.AreEqual( Sandbox.Graphics.CopyDepth( Desc( 4, 4, Volume ), 0 ), Sandbox.Graphics.CopyDepth( Desc( 8, 8, Volume ), 1 ) );
		Assert.AreNotEqual( Sandbox.Graphics.CopyDepth( Desc( 4, 2, Volume ), 0 ), Sandbox.Graphics.CopyDepth( Desc( 8, 8, Volume ), 1 ) );
		Assert.AreEqual( 1, Sandbox.Graphics.CopyDepth( Desc( 8, 6, NativeEngine.RuntimeTextureSpecificationFlags.TSPEC_TEXTURE_ARRAY ), 0 ), "an array's slice count isn't depth" );
	}
}
