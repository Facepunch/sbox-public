namespace Sandbox;

/// <summary>
/// One part of the HUD (vitals, weapon buckets etc) painted into the shared HudCanvas
/// </summary>
public abstract class HudSection
{
	public HudCanvas Canvas { get; internal set; }

	/// <summary>
	/// Paint order, lowest first
	/// </summary>
	public virtual int Order => 0;

	public virtual void Tick() { }

	/// <summary>
	/// Paint this section, in canvas pixels. Runs once for each area of the canvas its composite regions are in, see <see cref="IsPainting"/>
	/// </summary>
	public abstract void Paint( Painter painter );

	/// <summary>
	/// Screen rects the composite shader runs over. Everything painted (plus its glow) must sit inside them.
	/// </summary>
	public abstract void GetCompositeRegions( List<Rect> regions );

	/// <summary>
	/// Scale from canvas units to screen pixels.
	/// </summary>
	protected float ScaleToScreen => Canvas.ScaleToScreen;

	protected Rect CanvasRect => Canvas.Box.Rect;

	/// <summary>
	/// Whether the area being painted has any of <paramref name="region"/> in it. A section with regions far apart can skip what's in the others.
	/// </summary>
	protected bool IsPainting( Rect region ) => Canvas.PaintArea.Overlaps( region );

	protected Color Tint => Canvas.Layer.CurrentTint;
	protected float DigitGain => Canvas.Layer.DigitGain;
	protected float TextGain => Canvas.Layer.TextGain;
	protected float GlowRadius => Canvas.Layer.GlowRadius;

	protected internal Color PaintTint { get; set; } = Color.White;

	protected Color Tinted( Color color ) => color * PaintTint;

	protected Color Glowing( Color color ) => HudStyle.Brightened( color, DigitGain );
}
