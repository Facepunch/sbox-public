namespace Sandbox
{
	public partial class Material
	{

		/// <summary>
		/// Static materials for UI rendering purposes.
		/// </summary>
		public static class UI
		{
			/// <summary>
			/// As basic 2D drawing material. Supports Texture and vertex color.
			/// </summary>
			public static Material Basic { get; internal set; } = FromShader( "shaders/ui/ui_basic.shader" );

			/// <summary>
			/// CSS Box rendering
			/// </summary>
			public static Material Box { get; internal set; } = FromShader( "shaders/ui/ui_cssbox.shader" );

			/// <summary>
			/// Batched CSS Box rendering — reads per-box data from a StructuredBuffer
			/// </summary>
			internal static Material BatchedBox { get; set; } = FromShader( "shaders/ui/ui_cssbox_batched.shader" );

			/// <summary>
			/// CSS Text Rendering
			/// </summary>
			internal static Material Text { get; set; } = FromShader( "shaders/ui/ui_text.shader" );
			internal static Material BackdropFilter { get; set; } = FromShader( "shaders/ui/ui_backdropfilter.shader" );
			internal static Material Filter { get; set; } = FromShader( "shaders/ui/ui_filter.shader" );

			/// <summary>
			/// For filter: border-wrap( ... );
			/// </summary>
			internal static Material BorderWrap { get; set; } = FromShader( "shaders/ui/ui_borderwrap.shader" );

			/// <summary>
			/// For filter: drop-shadow( ... );
			/// </summary>
			internal static Material DropShadow { get; set; } = FromShader( "shaders/ui/ui_dropshadow.shader" );
		}
	}
}
