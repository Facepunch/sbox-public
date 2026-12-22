namespace Borealis.Shadows;

/// <summary>
/// DistantShadowCB in view_environment.slangh. Each level has its own orientation because the sun may
/// have moved slightly between fills. A zero texture index disables the lookup.
/// </summary>
internal struct DistantShadowConstants
{
	public Vector4 Right0, Down0, Depth0;
	public Vector4 Right1, Down1, Depth1;
}

internal partial class ShadowMapper
{
	internal readonly record struct DistantMaps( FarCascade Inner, FarCascade Outer );
	DistantMaps distant;

	/// <summary>
	/// Two logarithmically spaced static levels beyond the dynamic cascades. Each has its own scrolling
	/// window and change revisions. A stationary camera costs no shadow draws once the cache is warm.
	/// </summary>
	DistantMaps PrepareDistantMaps( in ShadowViewInfo fit, in ShadowLight light, bool leading, int shadowmapSize )
	{
		light.World?.TrackDistantSettles();
		var resolution = Limits.DistantShadowResolution;
		if ( fit.RootState.Capture ) resolution = Math.Min( resolution, shadowmapSize );
		float outer = Limits.DistantShadowDistance;
		float inner = MathF.Sqrt( Limits.CascadeDistance * outer );
		return new DistantMaps(
			PrepareDistantLevel( fit, light, leading, resolution, 1, inner ),
			PrepareDistantLevel( fit, light, leading, resolution, 2, outer ) );
	}

	FarCascade PrepareDistantLevel( in ShadowViewInfo fit, in ShadowLight light, bool leading, int resolution, int level, float radius )
	{
		var map = FarCascadeFor( fit.Camera, resolution, level );
		var changes = new RenderWorldChanges( light.StaticChanges, light.SettledChanges );
		var cascade = FitFarCascade( map, fit, light, StaticFilter.Any, changes, radius, true, out var window );
		var view = new ShadowViewDesc
		{
			Orthographic = true,
			ZNear = cascade.Near,
			ZFar = cascade.Far,
			Resolution = resolution,
			Root = leading ? fit.Root : null,
			DepthBias = Limits.DepthBias,
			SlopeScaledDepthBias = Limits.SlopeScale,
		};
		RenderFarCascade( map, ref view, window, false );
		return map;
	}

	// Unlike the far cascade the distant levels have no live pass to report newly settled objects.
	// The world collects one batch for all cameras. Test the same tags and sub-world as the shadow view.
	void AddNewlySettled( RenderWorld world, RenderView root, FarCascade map, CellRect window, Vector3 right, Vector3 up, float grid )
	{
		var recent = world.RecentSettles( map.SettledStamp, map.RestlessStamp, out var stamp, out var restless );

		foreach ( var i in recent )
		{
			if ( !root.Shows( world.Objects[i], world.SubWorlds[i] ) ) continue;
			var moved = world.MovedStamps[i];
			if ( !SettledCasters.SettledBy( moved, stamp, restless ) || SettledCasters.SettledBy( moved, map.SettledStamp, map.RestlessStamp ) )
				continue;

			AddBounds( world.BoundsCenter[i], world.BoundsExtents[i], window, right, up, grid );
		}

		map.SettledStamp = stamp;
		map.RestlessStamp = restless;
	}

	/// <summary>
	/// Resolve on the recording thread, after any lead view has provided its maps. World cell zero
	/// always lives at texel zero modulo the side, so the shader needs no moving origin or copy.
	/// </summary>
	internal DistantShadowConstants DistantConstants()
	{
		if ( distant.Inner is null ) return default;
		var data = new DistantShadowConstants();
		Project( distant.Inner, out data.Right0, out data.Down0, out data.Depth0 );
		Project( distant.Outer, out data.Right1, out data.Down1, out data.Depth1 );
		return data;

		static void Project( FarCascade map, out Vector4 right, out Vector4 down, out Vector4 depth )
		{
			float radius = map.Side * 0.5f * (1.0f - 1.0f / FarCacheCells);
			right = new Vector4( map.Rotation.Right / map.Side, map.Side / map.Cache.Resolution );
			down = new Vector4( -map.Rotation.Up / map.Side, radius * radius );
			depth = new Vector4( -map.Rotation.Forward / (2 * FarCacheDepthRange), map.Cache.Texture.BindlessIndex );
		}
	}
}
