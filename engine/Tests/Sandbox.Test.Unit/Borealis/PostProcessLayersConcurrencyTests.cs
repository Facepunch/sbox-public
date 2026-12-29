using Sandbox.Rendering;
using System;
using System.Collections.Concurrent;
using System.Threading;

namespace BorealisTests;

/// <summary>
/// Render-thread calls on <see cref="PostProcessLayers"/> must leave stage lists strictly read-only after main-thread
/// sorting so concurrent readers (<see cref="PostProcessLayers.Inputs"/>, <see cref="PostProcessLayers.InputsAt"/>)
/// never fail with <see cref="InvalidOperationException"/>.
/// </summary>
[TestClass]
public class PostProcessLayersConcurrencyTests
{
	[TestMethod]
	public void SortOrdersLayersByOrderThenCreationIndexAndIsIdempotent()
	{
		var layers = new PostProcessLayers();
		var high = layers.CreateLayer( Stage.AfterPostProcess );
		high.Order = 20;
		high.Name = "high";

		var midFirst = layers.CreateLayer( Stage.AfterPostProcess );
		midFirst.Order = 10;
		midFirst.Name = "mid-1";

		var midSecond = layers.CreateLayer( Stage.AfterPostProcess );
		midSecond.Order = 10;
		midSecond.Name = "mid-2";

		var low = layers.CreateLayer( Stage.AfterPostProcess );
		low.Order = -5;
		low.Name = "low";

		layers.Sort();

		var list = layers.Layers[Stage.AfterPostProcess];
		CollectionAssert.AreEqual( new[] { "low", "mid-1", "mid-2", "high" }, list.Select( x => x.Name ).ToArray() );

		// A second Sort() on an already-sorted list must not mutate the list or bump its version.
		using var enumerator = list.GetEnumerator();
		Assert.IsTrue( enumerator.MoveNext() );
		layers.Sort();
		Assert.IsTrue( enumerator.MoveNext() );
		Assert.AreSame( midFirst, enumerator.Current );
	}

	[TestMethod]
	public void DeferTonemapAndOutputRunUseSortedOrderWithoutMutating()
	{
		var layers = new PostProcessLayers();

		var customAfterTonemap = layers.CreateLayer( Stage.Tonemapping );
		customAfterTonemap.Order = 10;
		customAfterTonemap.CommandList = new CommandList( "late" ) { Enabled = false };

		var tonemap = layers.CreateLayer( Stage.Tonemapping );
		tonemap.Order = 0;
		tonemap.Uber = UberPostEffect.Tonemap;
		tonemap.UberRun = UberPostEffect.Tonemap;
		tonemap.CommandList = new CommandList( "tonemap" ) { Enabled = false };

		var lateRun = layers.CreateLayer( Stage.AfterPostProcess );
		lateRun.Order = 10;
		lateRun.Uber = UberPostEffect.FilmGrain;
		lateRun.UberRun = UberPostEffect.FilmGrain;
		lateRun.CommandList = new CommandList( "grain" ) { Enabled = false };

		var firstRun = layers.CreateLayer( Stage.AfterPostProcess );
		firstRun.Order = 0;
		firstRun.Uber = UberPostEffect.ColorAdjustments;
		firstRun.UberRun = UberPostEffect.ColorAdjustments;
		firstRun.CommandList = new CommandList( "grade" ) { Enabled = false };

		layers.Sort();

		Assert.IsNull( layers.DeferTonemap( true ), "a later layer in Tonemapping prevents deferring tonemap" );
		Assert.AreSame( firstRun, layers.OutputRun( true ), "the lowest-order AfterPostProcess uber run is selected" );
	}

	[TestMethod]
	public void ConcurrentRenderAndInputsReadsNeverThrowInvalidOperationException()
	{
		var layers = new PostProcessLayers();

		for ( int i = 0; i < 4; i++ )
		{
			var prepass = layers.CreateLayer( Stage.AfterDepthPrepass );
			prepass.Order = 10 - i;
			prepass.EarlyQueue = i % 2 == 0 ? PostProcessQueue.AsyncCompute : PostProcessQueue.Graphics;
			prepass.CommandList = new CommandList( $"prepass-{i}" ) { Enabled = false, DeclaredInputs = StageInputs.Color };

			var afterPost = layers.CreateLayer( Stage.AfterPostProcess );
			afterPost.Order = 10 - i;
			afterPost.Uber = UberPostEffect.ColorAdjustments;
			afterPost.UberRun = UberPostEffect.ColorAdjustments;
			afterPost.CommandList = new CommandList( $"post-{i}" ) { Enabled = false, DeclaredInputs = StageInputs.Color };
		}

		var tonemap = layers.CreateLayer( Stage.Tonemapping );
		tonemap.Order = 0;
		tonemap.Uber = UberPostEffect.Tonemap;
		tonemap.UberRun = UberPostEffect.Tonemap;
		tonemap.CommandList = new CommandList( "tonemap" ) { Enabled = false, DeclaredInputs = StageInputs.Color };

		layers.Sort();

		const int iterations = 20_000;
		var errors = new ConcurrentQueue<Exception>();
		using var start = new ManualResetEventSlim( false );

		var renderTask = Task.Run( () =>
		{
			start.Wait();
			try
			{
				for ( int i = 0; i < iterations; i++ )
				{
					_ = layers.DeferTonemap( true );
					_ = layers.OutputRun( true );
					layers.RenderEarlyPostProcess( Stage.AfterDepthPrepass, PostProcessQueue.AsyncCompute );
					layers.RenderEarlyPostProcess( Stage.AfterDepthPrepass, PostProcessQueue.Graphics );
					layers.OnRenderStage( Stage.AfterDepthPrepass );
					layers.OnRenderStage( Stage.Tonemapping );
					layers.OnRenderStage( Stage.AfterPostProcess );
					layers.SkippedStage( Stage.AfterDepthPrepass );
				}
			}
			catch ( Exception e )
			{
				errors.Enqueue( e );
			}
		} );

		var readerTask = Task.Run( () =>
		{
			start.Wait();
			try
			{
				for ( int i = 0; i < iterations; i++ )
				{
					_ = layers.Inputs;
					_ = layers.InputsAt( Stage.AfterDepthPrepass );
					_ = layers.InputsAt( Stage.Tonemapping );
					_ = layers.InputsAt( Stage.AfterPostProcess );
					_ = layers.DrawsAt( Stage.AfterPostProcess );
				}
			}
			catch ( Exception e )
			{
				errors.Enqueue( e );
			}
		} );

		start.Set();
		Task.WaitAll( renderTask, readerTask );

		Assert.AreEqual( 0, errors.Count, errors.TryPeek( out var first ) ? first.ToString() : null );
	}
}
