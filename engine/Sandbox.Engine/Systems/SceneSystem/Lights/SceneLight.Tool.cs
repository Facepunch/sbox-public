using System.Runtime.InteropServices;

namespace Sandbox;

public partial class SceneLight
{
	/// <summary>
	/// A light a native tool keeps (<c>IToolSceneHost::CreateLight</c>): its world's tool views light with it through
	/// stand-ins of its kind (<c>ToolSceneViews.ToolLights</c>), as it isn't one Borealis draws itself.
	/// </summary>
	internal bool IsToolLight { get; private set; }

	/// <summary>
	/// A light a native tool asked for, in <paramref name="world"/>, as its <c>LightDesc_t</c> describes it (derived values
	/// worked out by native), its bounds from that as native's <c>CreateLight</c> gave them.
	/// </summary>
	internal static SceneLight ForTool( SceneWorld world, in LightDescription description )
	{
		var light = new SceneLight { IsToolLight = true };
		light.MakeManagedLight( world, ToolCopy( description, default ) );
		return light;
	}

	/// <summary>
	/// The tool's description for it now, taken whole (native changed its <c>LightDesc_t</c>), keeping this light's
	/// modulators. Nothing when it's the same.
	/// </summary>
	internal void SetToolDescription( in LightDescription description )
	{
		var copy = ToolCopy( description, desc );
		if ( SameDescription( copy, desc ) ) return;

		desc = copy;
		described = true;
		if ( desc.Type == TypeDirectional ) KeepFixedBounds( true );
		else KeepBounds( DescriptionBounds( desc ) );
		NotifyChanged( Rendering.SceneObjectChange.Settings );
		BoundsVersion++;
	}

	/// <summary>
	/// Light as <paramref name="source"/> does (a native tool's light this one stands in for): its description copied whole
	/// (attenuation, falloff, range, cone, shadows), keeping this light's modulators. False when nothing changed.
	/// </summary>
	internal bool CopyDescription( SceneLight source )
	{
		var copy = ToolCopy( source.Description, desc );
		if ( SameDescription( copy, desc ) ) return false;

		desc = copy;
		described = true;
		NotifyChanged( Rendering.SceneObjectChange.Settings );
		return true;
	}

	static LightDescription ToolCopy( in LightDescription description, in LightDescription keep )
	{
		var copy = description;
		copy.LightModulatorOffset = keep.LightModulatorOffset;
		copy.LightModulatorCount = keep.LightModulatorCount;
		return copy;
	}

	static bool SameDescription( in LightDescription a, in LightDescription b ) =>
		MemoryMarshal.AsBytes( new ReadOnlySpan<LightDescription>( in a ) ).SequenceEqual( MemoryMarshal.AsBytes( new ReadOnlySpan<LightDescription>( in b ) ) );
}
