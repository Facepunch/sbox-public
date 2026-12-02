using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Source2.Shaders;

namespace Borealis.Backend;

/// <summary>The draw census attributes each model draw and GPU-driven multi-draw to the innermost GPU scope.</summary>
internal sealed partial class BackendContext
{
	readonly List<string> censusScopes = new();

	/// <summary>True while recording forward's compacted triangles.</summary>
	bool censusCompacted;

	string CensusPass => censusScopes.Count == 0 ? "(outside a layer)" : censusScopes[^1];

	void CensusBegin()
	{
		Census = device.Census is not null;
		CensusNote = null;
		censusScopes.Clear();
	}

	/// <summary>Charge commands since the last mark to the scope that recorded them before changing scopes.</summary>
	void CensusScope( string name, bool pop )
	{
		if ( device.Census is not { } census || recording is null ) return;
		census.Mark( recording.List, CensusPass );
		if ( pop )
		{
			if ( censusScopes.Count > 0 ) censusScopes.RemoveAt( censusScopes.Count - 1 );
		}
		else if ( name is not null )
		{
			censusScopes.Add( name );
		}

		CensusNote = null;
	}

	/// <summary>Snapshot the command counters before lending the list to game code.</summary>
	internal PassTimer.Recorded CensusMark() => recording?.List is { } list ? PassTimer.Recorded.Of( list ) : default;

	/// <summary>Count draws that game code records on the lent list as CPU-driven draws.</summary>
	internal void CensusGameDraw( PassTimer.Recorded before, string kind, string shader, string material, int instances, long triangles, bool indirect )
	{
		if ( device.Census is not { } census || recording?.List is not { } list ) return;
		var recorded = PassTimer.Recorded.Of( list ).Since( before );
		if ( recorded.Draws == 0 ) return;
		census.Add( new DrawCensus.Draw
		{
			Pass = CensusPass,
			Path = DrawCensus.Path.CpuDriven,
			Kind = kind,
			Shader = shader,
			Material = material,
			Calls = recorded.Draws,
			Pipelines = recorded.Pipelines,
			Sets = recorded.Sets,
			Instances = instances,
			MaxCommands = 1,
			Commands = indirect ? -1 : 1,
			Triangles = indirect ? -1 : triangles,
		} );
	}

	bool DrawCounted( GpuMaterial material, StringToken shaderMode, RenderMesh mesh, in RenderMesh.Draw draw, int firstInstance, int instances, int depthBias, float slopeScaledDepthBias, bool stripPixelShader, in IndirectDraws indirect )
	{
		var census = device.Census;
		var list = recording?.List;
		var before = list is null ? default : PassTimer.Recorded.Of( list );
		var drawn = DrawTimed( material, shaderMode, mesh, draw, firstInstance, instances, depthBias, slopeScaledDepthBias, stripPixelShader, indirect );
		if ( !drawn || census is null || list is null ) return drawn;

		var recorded = PassTimer.Recorded.Of( list ).Since( before );
		var counted = new DrawCensus.Draw
		{
			Pass = CensusPass,
			Path = DrawCensus.Path.CpuDriven,
			Kind = CensusNote ?? "(not said)",
			Material = material?.Name,
			Calls = recorded.Draws,
			Pipelines = recorded.Pipelines,
			Sets = recorded.Sets,
			Instances = instances,
			MaxCommands = indirect.Count == 0 ? 1 : indirect.Count,
		};

		if ( material is SurfaceMaterial surface )
		{
			counted.Shader = $"{DrawCensus.ShaderName( surface.Shader )} (surface)";
			counted.Mode = "surface";
		}
		else if ( material is BackendMaterial m && ReferenceEquals( lastKey.Material, m ) && lastKey.Variant is { } variant )
		{
			DrawCensus.Describe( counted, variant, lastKey.DepthOnly );
			counted.Layout = DrawCensus.LayoutName( lastKey.Layout );
		}
		else
		{
			counted.Shader = DrawCensus.ShaderName( (material as BackendMaterial)?.Shader?.Name );
		}

		if ( indirect.Count == 0 )
		{
			counted.Commands = 1;
			counted.Triangles = draw.IndexCount / 3 * (long)instances;
		}
		else
		{
			counted.Arguments = indirect.Arguments;
			counted.ArgumentsOffset = indirect.Offset;
			if ( indirect.CountBuffer.IsValid ) (counted.CountBuffer, counted.CountOffset) = (indirect.CountBuffer, indirect.CountOffset);
		}

		census.Add( counted );
		return drawn;
	}

	/// <summary>Count distinct materials per bucket. Assign its census ID on the first draw.</summary>
	void CensusBuckets( ReadOnlySpan<GpuDrivenBatch> batches )
	{
		var materials = new HashSet<GpuMaterial>( ReferenceEqualityComparer.Instance );
		for ( int b = 0; b < gpuDrivenBucketCount; b++ )
		{
			var bucket = gpuDrivenBuckets[b];
			materials.Clear();
			foreach ( var (_, index) in bucket.Batches ) materials.Add( batches[index].Material );
			bucket.CensusId = -1;
			bucket.CensusMaterials = materials.Count;
			bucket.CensusShader = bucket.Variant is { } variant ? DrawCensus.ShaderName( variant.Shader?.Name )
				: bucket.Batches.Count > 0 && batches[bucket.Batches[0].Batch].Material is SurfaceMaterial surface ? $"{DrawCensus.ShaderName( surface.Shader )} (surface)" : "(surface)";
		}
	}

	void CensusMultiDraw( GpuDrivenBucket bucket, DrawCensus.Path path, PassTimer.Recorded before, BufferHandle arguments, long offset, int count, long countOffset )
	{
		if ( device.Census is not { } census || recording is null ) return;
		if ( bucket.CensusId < 0 ) bucket.CensusId = census.NextBucket();

		var recorded = PassTimer.Recorded.Of( recording.List ).Since( before );
		var counted = new DrawCensus.Draw
		{
			Pass = CensusPass,
			Path = path,
			Kind = path == DrawCensus.Path.BucketIds ? (bucket.IdsShader ? "ids (borealis_gpu_driven_ids)" : "ids (own pixel shader)") : censusCompacted ? "compacted triangles" : "whole fragments",
			Bucket = bucket.CensusId,
			BucketMaterials = bucket.CensusMaterials,
			BucketBatches = bucket.Batches.Count,
			BucketKey = $"attributes {bucket.AttributesKey:x}{(bucket.DepthOnly ? " depth-only" : "")}{(bucket.NoColor ? " no-colour" : "")}{(bucket.PixelMaterial != 0 ? $" material {bucket.PixelMaterial}" : "")}",
			Material = bucket.Material?.Name,
			Layout = "pulled",
			Calls = recorded.Draws,
			Pipelines = recorded.Pipelines,
			Sets = recorded.Sets,
			MaxCommands = count,
			Arguments = arguments,
			ArgumentsOffset = offset,
			CountBuffer = countOffset >= 0 ? arguments : default,
			CountOffset = countOffset,
		};

		if ( bucket.Variant is { } variant )
		{
			DrawCensus.Describe( counted, variant, bucket.DepthOnly && path != DrawCensus.Path.BucketIds );
		}
		else
		{
			counted.Mode = "surface";
			counted.State = $"{(bucket.SurfaceState.TwoSided ? "two-sided" : "cull back")} {(bucket.Surface?.Pass.Pixel is null ? "no-ps" : "ps")}";
		}

		counted.Shader = bucket.CensusShader ?? counted.Shader;
		census.Add( counted );
	}

	/// <summary>The timed scope of the layer whose draws get scopes of their own (<see cref="BackendDevice.DrawScopesLayer"/>), -1 outside it.</summary>
	int drawScopes = -1;

	static readonly System.Collections.Concurrent.ConcurrentDictionary<object, string> drawScopeNames = new( ReferenceEqualityComparer.Instance );

	bool DrawScoped( GpuMaterial material, StringToken shaderMode, RenderMesh mesh, in RenderMesh.Draw draw, int firstInstance, int instances, int depthBias, float slopeScaledDepthBias, bool stripPixelShader, in IndirectDraws indirect )
	{
		var timer = device.PassTimer;
		var list = recording?.List;
		var scope = timer is not null && list is not null && material is not null
			? timer.Begin( list, drawScopeNames.GetOrAdd( material, static m => "CPU-driven " + (m is SurfaceMaterial s ? $"{DrawCensus.ShaderName( s.Shader )} (surface)" : DrawCensus.ShaderName( (m as BackendMaterial)?.Shader?.Name )) ), PassTimer.ScopeKind.Own, count: false )
			: -1;
		var drawn = DrawTimed( material, shaderMode, mesh, draw, firstInstance, instances, depthBias, slopeScaledDepthBias, stripPixelShader, indirect );
		timer?.End( list, scope );
		return drawn;
	}

	/// <summary>Returns the bucket's timing scope, or -1 when draw scopes are disabled.</summary>
	int BeginBucketScope( GpuDrivenBucket bucket )
	{
		if ( drawScopes < 0 || device.PassTimer is not { } timer || recording?.List is not { } list ) return -1;
		var key = (object)bucket.Variant?.Shader ?? bucket.SurfaceProgram;
		if ( key is null ) return -1;
		var name = drawScopeNames.GetOrAdd( key, static k => "bucket " + (k is SurfaceProgram p ? $"{DrawCensus.ShaderName( p.Compiled?.Name )} (surface)" : DrawCensus.ShaderName( (k as ShaderFile)?.Name )) );
		return timer.Begin( list, name, PassTimer.ScopeKind.Own, count: false );
	}
}
