namespace Editor
{
	public enum PenStyle
	{
		None,
		Solid,
		Dash,
		Dot,
		DashDot,
		DashDotDot
	}

	public enum ElideMode
	{
		Left,
		Right,
		Middle,
		None
	}

	public enum RenderMode
	{
		Normal = CompositionMode.CompositionMode_SourceOver,
		Plus = CompositionMode.CompositionMode_Plus,
		Multiply = CompositionMode.CompositionMode_Multiply,
		Screen = CompositionMode.CompositionMode_Screen,
		Overlay = CompositionMode.CompositionMode_Overlay,
		Darken = CompositionMode.CompositionMode_Darken,
		Lighten = CompositionMode.CompositionMode_Lighten,
		ColorDodge = CompositionMode.CompositionMode_ColorDodge,
		ColorBurn = CompositionMode.CompositionMode_ColorBurn,
		HardLight = CompositionMode.CompositionMode_HardLight,
		SoftLight = CompositionMode.CompositionMode_SoftLight,
		Difference = CompositionMode.CompositionMode_Difference,
		Exclusion = CompositionMode.CompositionMode_Exclusion,
	}

	internal enum StateFlag
	{
		None = 0x00000000,
		Enabled = 0x00000001,
		Raised = 0x00000002,
		Sunken = 0x00000004,
		Off = 0x00000008,
		NoChange = 0x00000010,
		On = 0x00000020,
		DownArrow = 0x00000040,
		Horizontal = 0x00000080,
		HasFocus = 0x00000100,
		Top = 0x00000200,
		Bottom = 0x00000400,
		FocusAtBorder = 0x00000800,
		AutoRaise = 0x00001000,
		MouseOver = 0x00002000,
		UpArrow = 0x00004000,
		Selected = 0x00008000,
		Active = 0x00010000,
		Window = 0x00020000,
		Open = 0x00040000,
		Children = 0x00080000,
		Item = 0x00100000,
		Sibling = 0x00200000,
		Editing = 0x00400000,
		KeyboardFocusChange = 0x00800000,
		HasEditFocus = 0x01000000,
		ReadOnly = 0x02000000,
		Small = 0x04000000,
		Mini = 0x08000000
	};

}

internal enum CompositionMode
{
	CompositionMode_SourceOver,
	CompositionMode_DestinationOver,
	CompositionMode_Clear,
	CompositionMode_Source,
	CompositionMode_Destination,
	CompositionMode_SourceIn,
	CompositionMode_DestinationIn,
	CompositionMode_SourceOut,
	CompositionMode_DestinationOut,
	CompositionMode_SourceAtop,
	CompositionMode_DestinationAtop,
	CompositionMode_Xor,

	//svg 1.2 blend modes
	CompositionMode_Plus,
	CompositionMode_Multiply,
	CompositionMode_Screen,
	CompositionMode_Overlay,
	CompositionMode_Darken,
	CompositionMode_Lighten,
	CompositionMode_ColorDodge,
	CompositionMode_ColorBurn,
	CompositionMode_HardLight,
	CompositionMode_SoftLight,
	CompositionMode_Difference,
	CompositionMode_Exclusion,

	// ROPs
	RasterOp_SourceOrDestination,
	RasterOp_SourceAndDestination,
	RasterOp_SourceXorDestination,
	RasterOp_NotSourceAndNotDestination,
	RasterOp_NotSourceOrNotDestination,
	RasterOp_NotSourceXorDestination,
	RasterOp_NotSource,
	RasterOp_NotSourceAndDestination,
	RasterOp_SourceAndNotDestination,
	RasterOp_NotSourceOrDestination,
	RasterOp_SourceOrNotDestination,
	RasterOp_ClearDestination,
	RasterOp_SetDestination,
	RasterOp_NotDestination
}

namespace Qt
{
	internal enum AspectRatioMode
	{
		IgnoreAspectRatio,
		KeepAspectRatio,
		KeepAspectRatioByExpanding
	}

	internal enum TransformationMode
	{
		FastTransformation,
		SmoothTransformation
	}

	internal enum QImageFormat
	{
		Invalid,
		Mono,
		MonoLSB,
		Indexed8,
		RGB32,
		ARGB32,
		ARGB32_Premultiplied,
		RGB16,
		ARGB8565_Premultiplied,
		RGB666,
		ARGB6666_Premultiplied,
		RGB555,
		ARGB8555_Premultiplied,
		RGB888,
		RGB444,
		ARGB4444_Premultiplied,
		RGBX8888,
		RGBA8888,
		RGBA8888_Premultiplied,
		BGR30,
		A2BGR30_Premultiplied,
		RGB30,
		A2RGB30_Premultiplied,
		Alpha8,
		Grayscale8,
		RGBX64,
		RGBA64,
		RGBA64_Premultiplied,
		Grayscale16,
		BGR888,
	}
}
