using Borealis;
using Sandbox.Rendering;
using System;
using GpuViewConstants = Borealis.Gpu.ViewConstants;

namespace EngineTests;

/// <summary>
/// <c>sort_cs</c>, which orders a sprite batch by distance: its one-group sort (<c>D_LOCAL</c>, for 2048 entries at most) puts
/// them in the same order as its dispatch per step of the network, ties included.
/// </summary>
[TestClass, DoNotParallelize]
public class SortComputeTests
{
	[TestMethod]
	[DataRow( 2 )]
	[DataRow( 16 )]
	[DataRow( 256 )]
	[DataRow( 2048 )]
	public void OneGroupSortsAsTheStepsDo( int count )
	{
		TestGraphics.Require();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		var previous = RenderBackend.Default;
		RenderBackend.SetDefault( borealis );
		var skips = borealis.Device.PipelinesOnBuilders;
		try
		{
			// Every dispatch waits for its pipeline: none is skipped while its variant is made
			borealis.Device.PipelinesOnBuilders = false;

			// Many ties, and the unused entries' FLT_MAX, as a batch's are
			var random = new Random( count );
			var distances = new float[count];
			for ( int i = 0; i < count; i++ ) distances[i] = random.Next( 4 ) == 0 ? float.MaxValue : random.Next( 32 ) * 0.5f;

			var steps = Sort( borealis, distances, local: false );
			var local = Sort( borealis, distances, local: true );
			CollectionAssert.AreEqual( steps, local, "the same order" );

			// And sorted: nearest first
			for ( int i = 1; i < count; i++ ) Assert.IsTrue( distances[steps[i - 1]] <= distances[steps[i]], $"entry {i} in order" );
			Assert.AreEqual( 0, borealis.ValidationErrors );
		}
		finally
		{
			borealis.Device.PipelinesOnBuilders = skips;
			RenderBackend.SetDefault( previous );
		}
	}

	static uint[] Sort( BorealisVulkanRenderBackend borealis, float[] distances, bool local )
	{
		var count = distances.Length;
		var identity = new uint[count];
		for ( int i = 0; i < count; i++ ) identity[i] = (uint)i;
		using Sandbox.GpuBuffer<uint> sort = new Sandbox.GpuBuffer<uint>( count );
		using Sandbox.GpuBuffer<float> distance = new Sandbox.GpuBuffer<float>( count );
		sort.SetData( identity.AsSpan() );
		distance.SetData( distances.AsSpan() );

		// As SpriteBatchSceneObject records it
		var shader = new ComputeShader( "shaders/passes/frame/sort_cs.shader" );
		var list = new CommandList( "Sort test" );
		list.Attributes.Set( "SortBuffer", sort );
		list.Attributes.Set( "DistanceBuffer", distance );
		list.Attributes.Set( "Count", count );
		list.Attributes.SetCombo( "D_CLEAR", 0 );
		if ( local )
		{
			list.Attributes.SetCombo( "D_LOCAL", 1 );
			list.DispatchCompute( shader, 256, 1, 1 );
			list.ResourceBarrierTransition( sort, ResourceState.UnorderedAccess, ResourceState.UnorderedAccess );
		}
		else
		{
			for ( var dim = 2; dim <= count; dim <<= 1 )
			{
				list.Attributes.Set( "Dim", dim );
				for ( var block = dim >> 1; block > 0; block >>= 1 )
				{
					list.Attributes.Set( "Block", block );
					list.DispatchCompute( shader, count, 1, 1 );
					list.ResourceBarrierTransition( sort, ResourceState.UnorderedAccess, ResourceState.UnorderedAccess );
					list.ResourceBarrierTransition( distance, ResourceState.UnorderedAccess, ResourceState.UnorderedAccess );
				}
			}
		}

		const int size = 16;
		using var color = borealis.Services.CreateTexture( TextureDesc.Target( size, size, TextureFormat.RGBA16161616F ), "sort colour" );
		using var depth = borealis.Services.CreateTexture( TextureDesc.Target( size, size, TextureFormat.D32FS8 ), "sort depth" );
		using var target = new ViewTarget( color, depth, null );
		using var frame = new BorealisVulkanFrame( borealis );
		using var view = new BorealisVulkanView( borealis ) { Viewport = new Rect( 0, 0, size, size ) };
		frame.Adopt( target, new GpuViewConstants { ViewportMaxZ = 1.0f } );

		using ( frame.Begin( view ) )
			list.ExecuteOnRenderThread();
		frame.End();
		frame.Release();
		borealis.Device.WaitIdle();
		var sorted = new uint[count];
		sort.GetData( sorted.AsSpan() );
		return sorted;
	}
}
