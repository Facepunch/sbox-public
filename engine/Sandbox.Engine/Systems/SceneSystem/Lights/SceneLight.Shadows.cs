using Borealis.Shadows;

namespace Sandbox;

public partial class SceneLight
{
	/// <summary>
	/// The renderer's light this writes (<see cref="WriteRender"/>), whose shadow report says what its shadow came to. Null
	/// until a renderer draws it.
	/// </summary>
	internal Borealis.LightObject RenderLight { get; set; }

	/// <summary>
	/// What this light's shadow came to, in words: its map's size, or why it has none (<c>Light.ShadowStatus</c>).
	/// </summary>
	internal virtual string ShadowStatus => RenderLight is { } light ? Describe( light.ShadowReport.Read() ) : "Not drawn yet";

	/// <summary>
	/// A shadow report in words, with how long ago a view lit with it.
	/// </summary>
	internal static string Describe( in ShadowReport report )
	{
		if ( report.Frame == 0 ) return "Not in any view yet";

		var text = DescribeMap( report );
		var frame = Borealis.RenderHost.Current?.FrameCount ?? report.Frame;
		return frame > report.Frame + 2 ? $"Out of view. Last: {text}" : text;
	}

	static string DescribeMap( in ShadowReport report )
	{
		if ( report.Resolution > 0 )
		{
			return report.Maps switch
			{
				6 => $"{report.Resolution}² cube map",
				> 1 => $"{report.Maps} cascades of {report.Resolution}²",
				_ => $"{report.Resolution}² map",
			};
		}

		return report.Denied switch
		{
			ShadowDenial.Off => "Shadows off",
			ShadowDenial.Baked => "Baked: its shadows are in the lightmap",
			ShadowDenial.QualityOff => "No shadow map: the quality settings turn this kind off",
			ShadowDenial.TooSmall => "No shadow map: too small on screen (r.shadows.size_cull_threshold)",
			ShadowDenial.Budget => "No shadow map: lights bigger on screen took the budget (r.shadows.max)",
			ShadowDenial.Full => "No shadow map: the view holds no more of this kind",
			ShadowDenial.NoLight => "No shadow: its color is black, so it lights nothing",
			ShadowDenial.TooManyLights => "Not lit: past the most lights a view packs",
			ShadowDenial.Waiting => "No shadow map yet: new, waiting for room in the frame's update budget (r.shadows.updates)",
			_ => "No shadow map",
		};
	}
}
