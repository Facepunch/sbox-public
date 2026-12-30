using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Borealis.Source2.Models;
using Editor;
using SceneTests;

namespace SceneTests;

/// <summary>
/// A scene compile stores a prop's geometry once however many copies the scene has, each drawn where it was.
/// </summary>
[TestClass, DoNotParallelize]
public sealed class SceneCompileCopiesTest
{
	static readonly Vector3[] corners = [new( 0, 0, 0 ), new( 40, 0, 0 ), new( 0, 30, 0 ), new( 0, 0, 20 ), new( 60, 50, 10 )];
	static readonly int[] triangles = [0, 1, 2, 0, 3, 1, 1, 4, 2];

	static Model Prop( float size = 1.0f )
	{
		var mesh = new Mesh( Material.Load( "materials/default/white.vmat" ) );
		mesh.CreateVertexBuffer<Vertex>( corners.Length, corners.Select( x => new Vertex( x * size, Vector3.Up, Vector3.Forward, new Vector4( x.x, x.y, 0, 0 ) ) ).ToArray() );
		mesh.CreateIndexBuffer( triangles.Length, triangles.AsSpan() );
		mesh.Bounds = BBox.FromPoints( corners.Select( x => x * size ) );
		return Model.Builder.AddMesh( mesh ).Create();
	}

	static readonly Transform[] places =
	[
		new( new Vector3( 100, 0, 0 ), Rotation.Identity ),
		new( new Vector3( 0, 200, 50 ), Rotation.From( 20, 90, 5 ), 2.0f ),
		new( new Vector3( -300, 10, 0 ), Rotation.FromYaw( 45 ), new Vector3( 1, 2, 3 ) ),
		new( new Vector3( -500, 10, 0 ), Rotation.FromYaw( 12 ), new Vector3( 1, 2, 3 ) ),
		new( new Vector3( 0, 0, 400 ), Rotation.FromPitch( 30 ), new Vector3( -1, 1, 1 ) ),
		new( new Vector3( 0, 90, 400 ), Rotation.FromPitch( 70 ), new Vector3( -1, 1, 1 ) ),
	];

	static SceneCompiler.AggregatePlan[] Plan( Model model, float maxChunkSize = 2048.0f )
	{
		var scene = Scene.CreateEditorScene();
		try
		{
			using var scope = scene.Push();
			var props = places.Select( place =>
			{
				var renderer = scene.CreateObject().AddComponent<ModelRenderer>();
				renderer.Model = model;
				renderer.WorldTransform = place;
				return renderer;
			} ).ToArray();

			var settings = new SceneCompilerSettings { MaxChunkSize = maxChunkSize };
			return SceneCompiler.Plan( [], props, [], settings, ( _, _ ) => Task.CompletedTask, CancellationToken.None ).GetAwaiter().GetResult().Aggregates;
		}
		finally
		{
			scene.Destroy();
		}
	}

	/// <summary>
	/// Every corner drawn, in world space and with its lightmap coordinate, as the saved file has it.
	/// </summary>
	static List<(Vector3 Position, Vector2 Lightmap)> Drawn( SceneCompiler.AggregatePlan plan, out ModelMesh mesh, out SceneCompileStatistics statistics )
	{
		statistics = new SceneCompileStatistics();
		var (model, fragments) = SceneCompiler.Build( plan, "maps/copies.vmdl", statistics );
		mesh = ModelFile.Read( model.SaveToVmdl(), _ => null ).Meshes.Single();
		Assert.AreEqual( fragments.Count, mesh.DrawCalls.Count );

		var corners = new List<(Vector3, Vector2)>();
		for ( int d = 0; d < fragments.Count; d++ )
		{
			var draw = mesh.DrawCalls[d];
			for ( int i = 0; i < draw.IndexCount; i++ )
			{
				var vertex = (int)mesh.IndexBuffers[0][draw.StartIndex + i];
				var position = Read<Vector3>( mesh, draw, vertex, "POSITION", 0 );
				corners.Add( (fragments[d].LocalTransform.PointToWorld( position.Value ), Read<Vector2>( mesh, draw, vertex, "TEXCOORD", 3 ) ?? default) );
				Assert.IsTrue( fragments[d].Bounds.Grow( 0.01f ).Contains( position.Value ) );
			}
		}

		return corners;
	}

	static T? Read<T>( ModelMesh mesh, MeshDrawCall draw, int vertex, string semantic, int index ) where T : unmanaged
	{
		foreach ( var (buffer, offset) in draw.VertexBuffers )
		{
			var source = mesh.VertexBuffers[buffer];
			foreach ( var field in source.Fields )
			{
				if ( field.Semantic.Equals( semantic, StringComparison.OrdinalIgnoreCase ) && field.SemanticIndex == index )
					return MemoryMarshal.Read<T>( source.Data.AsSpan()[(offset + (draw.BaseVertex + vertex) * source.Stride + field.Offset)..] );
			}
		}

		return null;
	}

	// Reading a file numbers copies' vertices in a buffer that stands for the stored ones
	static MeshVertexBuffer[] Stored( ModelMesh mesh ) => [.. mesh.VertexBuffers.Where( x => x.Shared is null )];

	static void AssertSame( IEnumerable<Vector3> expected, IEnumerable<Vector3> actual )
	{
		static Vector3[] Sorted( IEnumerable<Vector3> x ) => [.. x.OrderBy( v => MathF.Round( v.x, 1 ) ).ThenBy( v => MathF.Round( v.y, 1 ) ).ThenBy( v => MathF.Round( v.z, 1 ) )];
		var (a, b) = (Sorted( expected ), Sorted( actual ));
		Assert.AreEqual( a.Length, b.Length );
		for ( int i = 0; i < a.Length; i++ ) Assert.IsTrue( a[i].AlmostEqual( b[i], 0.01f ), $"{i}: {a[i]} {b[i]}" );
	}

	static IEnumerable<Vector3> Expected( float size = 1.0f ) => places.SelectMany( place => triangles.Select( i => place.PointToWorld( corners[i] * size ) ) );

	/// <summary>
	/// Copies scaled evenly are one, copies stretched or mirrored alike are one each.
	/// </summary>
	[TestMethod]
	public void StoresCopiesOnce()
	{
		var plan = Plan( Prop() ).Single();
		var drawn = Drawn( plan, out var mesh, out var statistics );

		AssertSame( Expected(), drawn.Select( x => x.Position ) );
		Assert.AreEqual( 3 * corners.Length, Stored( mesh ).Single().Count );
		Assert.AreEqual( 3 * triangles.Length, mesh.IndexBuffers.Single().Count );
		Assert.AreEqual( 3 * corners.Length, (int)statistics.VertexCount );
		Assert.AreEqual( 3 * triangles.Length / 3, (int)statistics.TriangleCount );
	}

	/// <summary>
	/// Copies in a lightmap share everything but their coordinates in it.
	/// </summary>
	[TestMethod]
	public void GivesEachCopyItsLightmapCoordinates()
	{
		var plan = Plan( Prop() ).Single();
		var lit = plan with
		{
			Lightmapped = true,
			Chunks = [.. plan.Chunks.Select( ( x, i ) => x with { Streams = x.Streams | SceneCompiler.CompiledStreams.Lightmap, LightmapOffset = new Vector2( i * 100, i ) } )],
		};

		var drawn = Drawn( lit, out var mesh, out _ );

		AssertSame( Expected(), drawn.Select( x => x.Position ) );
		Assert.AreEqual( 2, Stored( mesh ).Length );
		Assert.AreEqual( 3 * corners.Length, Stored( mesh )[0].Count );
		Assert.AreEqual( places.Length * corners.Length, Stored( mesh )[1].Count );

		for ( int i = 0; i < drawn.Count; i++ )
			Assert.AreEqual( new Vector2( i / triangles.Length * 100, i / triangles.Length ), drawn[i].Lightmap );
	}

	/// <summary>
	/// Copies cut into pieces share the pieces, and a prop the scene has once is stored in world space.
	/// </summary>
	[TestMethod]
	public void SharesThePiecesOfLargeCopies()
	{
		var plans = Plan( Prop( 10.0f ), maxChunkSize: 500.0f );
		var chunks = plans.SelectMany( x => x.Chunks ).ToArray();
		Assert.IsTrue( chunks.Length > places.Length );
		Assert.IsTrue( chunks.Select( x => x.Vertices ).Distinct().Count() < chunks.Length );

		AssertSame( Expected( 10.0f ), plans.SelectMany( x => Drawn( x, out _, out _ ) ).Select( x => x.Position ) );
	}
}
