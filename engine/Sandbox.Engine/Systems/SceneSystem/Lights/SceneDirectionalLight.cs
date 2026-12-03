using System;
using NativeEngine;

namespace Sandbox;

/// <summary>
/// A directional scene light that is used to mimic sun light in a <see cref="SceneWorld"/>.
/// Direction is controlled by this object's <see cref="Rotation"/>.
/// </summary>
[Expose]
public sealed class SceneDirectionalLight : SceneLight
{
	/// <summary>
	/// Ambient light color outside of all light probes.
	/// </summary>
	[Obsolete( "Use AmbientLight Component or World.AmbientLightColor Instead." )] public Color SkyColor { get; set; }

	/// <summary>A sun lights its world (as its sun, or an extra one); it isn't drawn.</summary>
	internal override bool LightsWorld => true;

	/// <summary>
	/// What it is in the lighting a renderer last worked out, and where its shadow report is: <see cref="SunRole.Slot"/> 0 the
	/// primary sun, n the nth extra sun, -1 not lighting, <see cref="int.MaxValue"/> past the extra suns there's room for.
	/// Replaced whole, so a read sees one role.
	/// </summary>
	internal SunRole Role { get; set; }

	/// <summary>A directional light's role and the report it has in that role (a fresh one for each light taking it).</summary>
	internal sealed record SunRole( int Slot, Borealis.Shadows.ShadowReportSlot Report );

	/// <summary><see cref="Role"/>'s slot, or -1 before a renderer has worked one out.</summary>
	internal int SunSlot => Role?.Slot ?? -1;

	internal override string ShadowStatus
	{
		get
		{
			if ( Role is not { } role ) return "Not drawn yet";
			return role.Slot switch
			{
				< 0 => "Not lighting: turned off",
				0 => $"Primary sun, as the last enabled directional light added: cascades and contact shadows. {Describe( role.Report.Read() )}",
				int.MaxValue => $"Not lighting: a world lights with one primary sun and {Borealis.SceneLighting.MaxExtraSuns} extra suns, all taken",
				_ => $"Extra sun: a directional light added after it is the primary sun. One map out to {Borealis.Shadows.ShadowMapper.ExtraSunShadowDistance:0} units; cascade and contact shadow settings don't apply. {Describe( role.Report.Read() )}",
			};
		}
	}

	public SceneDirectionalLight( SceneWorld sceneWorld, Rotation rotation, Color color ) : base()
	{
		Assert.IsValid( sceneWorld );

		MakeManagedLight( sceneWorld, NewDescription( TypeDirectional, rotation.Backward ) );

		LightColor = color;
	}

	/// <summary>
	/// Control number of shadow cascades
	/// </summary>
	public int ShadowCascadeCount
	{
		get { return Description.ShadowCascadeCount; }
		set { SetCascades( value, ShadowCascadeSplitRatio, Description.CascadeDistanceScale ); NotifyChanged( Rendering.SceneObjectChange.Settings ); }
	}

	public float ShadowCascadeSplitRatio
	{
		get { return Description.ShadowCascadeSplitRatio; }
		set { SetCascades( ShadowCascadeCount, value, Description.CascadeDistanceScale ); NotifyChanged( Rendering.SceneObjectChange.Settings ); }
	}

	/// <summary>
	/// Include static shadow casters independently of the light's baked-light index.
	/// </summary>
	public bool IncludeStaticShadowCasters
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			NotifyChanged( Rendering.SceneObjectChange.Settings );
		}
	}

	/// <summary>
	/// Set the max distance of the shadow cascade
	/// </summary>
	public void SetCascadeDistanceScale( float distance )
	{
		SetCascades( ShadowCascadeCount, ShadowCascadeSplitRatio, distance ); NotifyChanged( Rendering.SceneObjectChange.Settings );
	}
}
