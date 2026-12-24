using Sandbox.Engine;
using Sandbox.UI;

namespace UITests;

/// <summary>
/// Cached layer bounds must contain outset box-shadows and refresh when style or layout changes.
/// </summary>
[TestClass]
[DoNotParallelize]
public class PanelLayerBoundsTest
{
	[TestCleanup]
	public void Cleanup()
	{
		GlobalContext.Current.UISystem.Clear();
	}

	static Panel Styled( string boxShadow, string style = null )
	{
		var root = UiTesting.CreateRoot();

		var panel = root.AddChild<Panel>();
		panel.Style.Width = 200;
		panel.Style.Height = 80;
		Assert.IsTrue( panel.Style.Set( "isolation", "isolate" ) );
		if ( style is not null ) panel.Style.Set( style );

		if ( boxShadow is not null )
			Assert.IsTrue( panel.Style.Set( "box-shadow", boxShadow ), boxShadow );

		root.BuildStyleRules();
		root.Layout();
		Assert.IsTrue( panel.HasPanelLayer );

		return panel;
	}

	[TestMethod]
	public void NoShadowLeavesTheLayerAtTheMarginBox()
	{
		var panel = Styled( null );
		Assert.AreEqual( panel.Box.RectOuter, panel.PanelLayerBounds, "nothing to make room for" );
	}

	[TestMethod]
	public void AnInsetShadowNeedsNoRoom()
	{
		var panel = Styled( "inset 0px 12px 0px red" );
		Assert.AreEqual( panel.Box.RectOuter, panel.PanelLayerBounds, "an inset shadow draws inside the box" );
	}

	[TestMethod]
	public void AHardOffsetShadowGrowsTheSideItFallsOn()
	{
		var panel = Styled( "0px 12px 0px red" );

		var outer = panel.Box.RectOuter;
		var layer = panel.PanelLayerBounds;
		var scale = panel.ScaleToScreen;

		Assert.AreEqual( outer.Top, layer.Top, 0.01f, "a downward shadow needs no room above" );
		Assert.AreEqual( outer.Left, layer.Left, 0.01f, "nor to the left" );
		Assert.AreEqual( outer.Right, layer.Right, 0.01f, "nor to the right" );
		Assert.AreEqual( outer.Bottom + 12f * scale, layer.Bottom, 0.01f, "and 12px below, where it lands" );
	}

	[TestMethod]
	[DataRow( "0px 0px 10px 4px red", 19f )]
	[DataRow( "0px 0px 1px 4px red", 6f )]
	public void BlurAndSpreadReachEverySide( string shadow, float reach )
	{
		var panel = Styled( shadow );
		Assert.AreEqual( 1f, panel.ScaleToScreen );

		var outer = panel.Box.RectOuter;
		var layer = panel.PanelLayerBounds;

		Assert.AreEqual( outer.Left - reach, layer.Left, 0.01f );
		Assert.AreEqual( outer.Top - reach, layer.Top, 0.01f );
		Assert.AreEqual( outer.Right + reach, layer.Right, 0.01f );
		Assert.AreEqual( outer.Bottom + reach, layer.Bottom, 0.01f );
	}

	[TestMethod]
	public void SeveralShadowsTakeTheWidestReachPerSide()
	{
		var panel = Styled( "-20px 0px 0px red, 0px 30px 0px blue" );

		var outer = panel.Box.RectOuter;
		var layer = panel.PanelLayerBounds;
		var scale = panel.ScaleToScreen;

		Assert.AreEqual( outer.Left - 20f * scale, layer.Left, 0.01f, "the leftward shadow decides the left" );
		Assert.AreEqual( outer.Bottom + 30f * scale, layer.Bottom, 0.01f, "the downward one decides the bottom" );
		Assert.AreEqual( outer.Right, layer.Right, 0.01f, "and neither reaches right" );
		Assert.AreEqual( outer.Top, layer.Top, 0.01f, "or up" );
	}

	[TestMethod]
	public void AFullyTransparentShadowIsIgnored()
	{
		var panel = Styled( "0px 40px 0px rgba( 0, 0, 0, 0 )" );
		Assert.AreEqual( panel.Box.RectOuter, panel.PanelLayerBounds, "an invisible shadow is not drawn, so needs no room" );
	}

	[TestMethod]
	[DataRow( "margin: 20px;" )]
	[DataRow( "margin-bottom: -10px;" )]
	public void ShadowBoundsOriginateAtTheBorderBox( string style )
	{
		var panel = Styled( "0px 12px 0px red", style );
		var expected = panel.Box.RectOuter;
		expected.Add( panel.Box.Rect + new Vector2( 0, 12f * panel.ScaleToScreen ) );

		Assert.AreEqual( expected, panel.PanelLayerBounds );
	}

	[TestMethod]
	public void FractionalShadowBoundsRoundOutward()
	{
		var panel = Styled( "-0.5px 0.5px 0px red" );
		Assert.AreEqual( 1f, panel.ScaleToScreen );
		Assert.AreEqual( panel.Box.Rect.Grow( 1, 0, 0, 1 ), panel.PanelLayerBounds );
	}

	[TestMethod]
	public void BoundsRefreshWhenShadowsChangeOrAreRemoved()
	{
		var panel = Styled( "0px 12px 0px red" );
		var root = panel.FindRootPanel();
		var original = panel.PanelLayerBounds;

		Assert.IsTrue( panel.Style.Set( "box-shadow", "-20px 0px 0px red" ) );
		root.Layout();
		Assert.AreEqual( panel.Box.Rect.Grow( 20f * panel.ScaleToScreen, 0, 0, 0 ), panel.PanelLayerBounds );
		Assert.AreNotEqual( original, panel.PanelLayerBounds );

		Assert.IsTrue( panel.Style.Set( "box-shadow", "none" ) );
		root.Layout();
		Assert.AreEqual( panel.Box.RectOuter, panel.PanelLayerBounds );
	}

	[TestMethod]
	public void BoundsRefreshWhenPanelMovesOrResizes()
	{
		var panel = Styled( "0px 12px 0px red", "position: absolute; left: 10px; top: 20px;" );
		var root = panel.FindRootPanel();
		var original = panel.PanelLayerBounds;

		panel.Style.Set( "left: 50px; top: 60px; width: 300px; height: 100px;" );
		root.Layout();

		Assert.AreNotEqual( original, panel.PanelLayerBounds );
		Assert.AreEqual( panel.Box.Rect.Grow( 0, 0, 0, 12f * panel.ScaleToScreen ), panel.PanelLayerBounds );
	}

	/// <summary>
	/// mask-angle is written in degrees, and the layer mask handed to the compositor (which takes degrees)
	/// must rotate by exactly that - not by the value read as radians.
	/// </summary>
	[TestMethod]
	public void MaskAngleInDegreesRotatesTheHeadlessLayerMask()
	{
		var root = UiTesting.CreateRoot();
		var panel = root.AddChild<Panel>();
		panel.Style.Width = 200;
		panel.Style.Height = 80;
		panel.Style.MaskImage = Texture.White;
		Assert.IsTrue( panel.Style.Set( "mask-angle", "160deg" ) );

		root.BuildStyleRules();
		root.Layout();

		Assert.IsTrue( panel.HasPanelLayer );
		Assert.IsTrue( panel.PanelLayerMask.HasValue );
		Assert.AreEqual( 160f, panel.PanelLayerMask.Value.Rotation, 0.01f, "mask-angle: 160deg rotates the mask 160 degrees" );
	}

	/// <summary>
	/// A baked mask-image gradient writes its own angle into mask-angle. That must be in degrees too, the
	/// same unit as an explicit mask-angle, so the layer mask still rotates by the gradient's angle.
	/// CSS 90deg ("to right") is 90 in the engine's to-bottom convention.
	/// </summary>
	[TestMethod]
	public void MaskImageLinearGradientAngleIsStoredAndAppliedInDegrees()
	{
		var root = UiTesting.CreateRoot();
		var panel = root.AddChild<Panel>();
		panel.Style.Width = 200;
		panel.Style.Height = 80;
		Assert.IsTrue( panel.Style.Set( "mask-image", "linear-gradient(90deg, black, transparent)" ) );

		Assert.IsTrue( panel.Style.MaskAngle.HasValue, "the gradient sets mask-angle" );
		Assert.AreEqual( 90f, panel.Style.MaskAngle.Value.GetPixels( 1 ), 0.01f, "stored in degrees, not radians" );

		root.BuildStyleRules();
		root.Layout();

		Assert.IsTrue( panel.HasPanelLayer );
		Assert.IsTrue( panel.PanelLayerMask.HasValue );
		Assert.AreEqual( 90f, panel.PanelLayerMask.Value.Rotation, 0.01f, "and the layer mask rotates 90 degrees" );
	}

	/// <summary>
	/// A 200x80 panel masked by Texture.White with the given extra declarations; returns the panel and the
	/// mask rect the layer hands to the compositor.
	/// </summary>
	static (Panel Panel, Rect Mask) Masked( string style )
	{
		var root = UiTesting.CreateRoot();
		var panel = root.AddChild<Panel>();
		panel.Style.Width = 200;
		panel.Style.Height = 80;
		panel.Style.MaskImage = Texture.White;
		if ( style is not null ) Assert.IsTrue( panel.Style.Set( style ), style );

		root.BuildStyleRules();
		root.Layout();

		Assert.AreEqual( 1f, panel.ScaleToScreen );
		Assert.IsTrue( panel.HasPanelLayer );
		Assert.IsTrue( panel.PanelLayerMask.HasValue );
		return (panel, panel.PanelLayerMask.Value.Rect);
	}

	/// <summary>
	/// mask-position-x in pixels moves the layer mask right by that much, and leaves it vertically alone.
	/// </summary>
	[TestMethod]
	public void MaskPositionXInPixelsShiftsTheLayerMask()
	{
		var (_, baseline) = Masked( null );
		var (panel, mask) = Masked( "mask-position-x: 20px;" );

		Assert.AreEqual( panel.Box.RectOuter.Left, baseline.Left, 0.01f, "unpositioned, the mask starts at the panel's left" );
		Assert.AreEqual( baseline.Left + 20f, mask.Left, 0.01f, "mask-position-x: 20px moves it 20px right" );
		Assert.AreEqual( baseline.Top, mask.Top, 0.01f, "and not up or down" );
		Assert.AreEqual( baseline.Size, mask.Size, "without resizing it" );
	}

	/// <summary>
	/// mask-position-y in pixels moves the layer mask down by that much, and leaves it horizontally alone.
	/// </summary>
	[TestMethod]
	public void MaskPositionYInPixelsShiftsTheLayerMask()
	{
		var (_, baseline) = Masked( null );
		var (panel, mask) = Masked( "mask-position-y: 10px;" );

		Assert.AreEqual( panel.Box.RectOuter.Top, baseline.Top, 0.01f, "unpositioned, the mask starts at the panel's top" );
		Assert.AreEqual( baseline.Top + 10f, mask.Top, 0.01f, "mask-position-y: 10px moves it 10px down" );
		Assert.AreEqual( baseline.Left, mask.Left, 0.01f, "and not sideways" );
		Assert.AreEqual( baseline.Size, mask.Size, "without resizing it" );
	}

	/// <summary>
	/// A percentage mask-position-x moves a mask smaller than the panel along it, keeping its mask-size.
	/// </summary>
	[TestMethod]
	public void MaskPositionXPercentShiftsASmallerLayerMask()
	{
		var (panel, baseline) = Masked( "mask-size: 50px 50px;" );
		var (_, mask) = Masked( "mask-size: 50px 50px; mask-position-x: 50%;" );
		var outer = panel.Box.RectOuter;

		Assert.AreEqual( new Vector2( 50, 50 ), baseline.Size, "mask-size sizes the mask" );
		Assert.AreEqual( outer.Left, baseline.Left, 0.01f, "unpositioned, the mask starts at the panel's left" );
		Assert.AreEqual( new Vector2( 50, 50 ), mask.Size, "positioning keeps the mask-size" );
		Assert.IsTrue( mask.Left > baseline.Left + 1f, $"mask-position-x: 50% moves the mask right (left {mask.Left}, was {baseline.Left})" );
		Assert.IsTrue( mask.Right <= outer.Right + 0.01f, $"and keeps it inside the panel (right {mask.Right}, panel {outer.Right})" );
		Assert.AreEqual( baseline.Top, mask.Top, 0.01f, "and not up or down" );
	}
}
