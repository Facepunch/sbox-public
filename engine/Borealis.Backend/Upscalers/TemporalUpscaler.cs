using Borealis.Gpu;
using Borealis.Vulkan;
using System.IO;
using System.Runtime.InteropServices;

namespace Borealis.Backend.Upscalers;

/// <summary>The temporal upscalers a player can choose.</summary>
public enum TemporalUpscalerKind
{
	/// <summary>AMD FidelityFX Super Resolution 3.</summary>
	Fsr3,

	/// <summary>NVIDIA DLSS: NVIDIA's GPUs only.</summary>
	Dlss,
}

/// <summary>NVIDIA's DLSS quality modes, as NGX numbers them (<c>NVSDK_NGX_PerfQuality_Value</c>).</summary>
public enum DlssMode
{
	/// <summary>Chosen by the library from the render to display ratio.</summary>
	Auto = -1,

	/// <summary>Half the display's resolution (NVIDIA's Performance, 50%).</summary>
	Performance = 0,

	/// <summary>NVIDIA's Balanced, 58%.</summary>
	Balanced = 1,

	/// <summary>NVIDIA's Quality, 66.7%.</summary>
	Quality = 2,

	/// <summary>A third of the display's resolution (NVIDIA's Ultra Performance, 33.3%).</summary>
	UltraPerformance = 3,

	/// <summary>NVIDIA's Ultra Quality, where the driver offers it.</summary>
	UltraQuality = 4,

	/// <summary>Deep Learning Anti-Aliasing: native resolution.</summary>
	Dlaa = 5,
}

/// <summary>
/// How a DLSS context is made, where the library takes it (<see cref="TemporalUpscaler.UpscalerFeatures.DlssOptions"/>):
/// the quality mode and the render preset (<c>NVSDK_NGX_DLSS_Hint_Render_Preset</c>: 0 is DLSS's default for the mode,
/// 10 to 13 are presets J, K, L and M).
/// </summary>
public readonly record struct DlssOptions( DlssMode Mode, int Preset )
{
	/// <summary>The library's choice of mode and DLSS's default preset.</summary>
	public static DlssOptions Default => new( DlssMode.Auto, 0 );
}

/// <summary>
/// Records FSR3 or DLSS into the frame's command list using a native upscaler library: Borealis.Dlss
/// (<c>engine/Borealis.Dlss.Native</c>, DLSS through NGX on Linux) where it's built, the engine's otherwise.
/// Each context has fixed render and display sizes and expects HDR colour and reverse-Z depth.
/// </summary>
public sealed unsafe class TemporalUpscaler : IDisposable
{
	/// <summary>The libraries looked for, in order: the first found is used.</summary>
	static readonly string[] LibraryNames = ["borealis_dlss", "borealis_upscalers"];

	/// <summary>What the loaded library can do (<c>BorealisUpscalersCaps</c>; the engine's library has FSR3 and DLSS).</summary>
	[Flags]
	public enum UpscalerFeatures
	{
		/// <summary>No library.</summary>
		None = 0,

		/// <summary>AMD FidelityFX Super Resolution 3.</summary>
		Fsr3 = 1 << 0,

		/// <summary>NVIDIA DLSS Super Resolution.</summary>
		Dlss = 1 << 1,

		/// <summary>DLSS quality modes, render presets, NVIDIA's optimal render sizes and any render scale.</summary>
		DlssOptions = 1 << 2,

		/// <summary>DLSS sharpens its output with NVIDIA Image Scaling's NVSharpen, by <see cref="Frame.Sharpness"/>.</summary>
		DlssSharpening = 1 << 3,
	}

	/// <summary>The images a frame's upscale reads and writes, as the library takes them.</summary>
	[StructLayout( LayoutKind.Sequential )]
	struct Image
	{
		public ulong Handle, View;
		public int Format;
		public uint Width, Height;
	}

	[StructLayout( LayoutKind.Sequential )]
	struct DeviceInfo
	{
		public ulong Instance, PhysicalDevice, Device, GetInstanceProcAddr;
	}

	[StructLayout( LayoutKind.Sequential )]
	struct DlssCreateInfo
	{
		public uint StructSize;
		public int Quality, Preset, Flags;
		public uint RenderWidth, RenderHeight, DisplayWidth, DisplayHeight;
	}

	[StructLayout( LayoutKind.Sequential )]
	struct DlssOptimal
	{
		public uint RenderWidth, RenderHeight, MinWidth, MinHeight, MaxWidth, MaxHeight;
	}

	[StructLayout( LayoutKind.Sequential )]
	struct DispatchInfo
	{
		public ulong CommandBuffer;
		public Image Color, Depth, MotionVectors, Output;
		public float JitterX, JitterY;
		public uint RenderWidth, RenderHeight;
		public float Sharpness, FrameTimeDeltaMs, CameraNear, CameraFovVertical;
		public int Reset;
	}

	static readonly object loadLock = new();
	static nint library;
	static bool tried;
	static delegate* unmanaged< DeviceInfo*, delegate* unmanaged< int, byte*, void >, int > load;
	static delegate* unmanaged< uint, uint, uint, uint, int, int, nint > fsr3Create;
	static delegate* unmanaged< nint, DispatchInfo*, int > fsr3Dispatch;
	static delegate* unmanaged< nint, void > fsr3Destroy;
	static delegate* unmanaged< byte*, int, int > dlssInstanceExtensions;
	static delegate* unmanaged< ulong, ulong, ulong, byte*, int, int > dlssDeviceExtensions;
	static delegate* unmanaged< int, int, nint > dlssCreate;
	static delegate* unmanaged< nint, DispatchInfo*, int > dlssDispatch;
	static delegate* unmanaged< nint, void > dlssDestroy;

	// Borealis.Dlss's own, null in the engine's library
	static delegate* unmanaged< DlssCreateInfo*, nint > dlssCreateEx;
	static delegate* unmanaged< uint, uint, int, DlssOptimal*, int > dlssOptimal;
	static delegate* unmanaged< byte*, int, int > dlssDescribe;
	static delegate* unmanaged< void > unload;
	static UpscalerFeatures features;

	// The device the library loaded Vulkan from: one at a time, kept while contexts made on it are live (each destroys its
	// images through it). Under loadLock
	static Device loadedFor;
	static int live;

	/// <summary>Where the library's messages go: severity (0 information, 1 warning, 2 error) and text.</summary>
	public static Action<int, string> Message { get; set; }

	/// <summary>Where to look first for the library; the engine's native folder beside the application otherwise.</summary>
	public static string Directory { get; set; }

	/// <summary>Whether a library is there to call (Windows builds have the engine's, Linux builds Borealis.Dlss).</summary>
	public static bool Available => Load();

	/// <summary>What the library can do; none without one.</summary>
	public static UpscalerFeatures Features => Load() ? features : UpscalerFeatures.None;

	/// <summary>The library's file, or null without one.</summary>
	public static string LibraryPath { get; private set; }

	/// <summary>What the library says it is (Borealis.Dlss: its DLSS SDK version), or its file name.</summary>
	public static string Description
	{
		get
		{
			if ( !Load() ) return null;
			if ( dlssDescribe == null ) return Path.GetFileName( LibraryPath );
			return Text( ( p, n ) => dlssDescribe( p, n ) );
		}
	}

	static bool Load()
	{
		lock ( loadLock )
		{
			if ( tried ) return library != 0;
			tried = true;
			foreach ( var libraryName in LibraryNames )
				foreach ( var directory in Candidates() )
				{
					var path = Path.Combine( directory, EngineFolders.Library( libraryName ) );
					if ( !File.Exists( path ) || !NativeLibrary.TryLoad( path, out var handle ) ) continue;

					nint Export( string name ) => NativeLibrary.GetExport( handle, name );
					nint Optional( string name ) => NativeLibrary.TryGetExport( handle, name, out var export ) ? export : 0;
					try
					{
						load = (delegate* unmanaged< DeviceInfo*, delegate* unmanaged< int, byte*, void >, int >)Export( "BorealisUpscalersLoad" );
						fsr3Create = (delegate* unmanaged< uint, uint, uint, uint, int, int, nint >)Export( "BorealisFsr3Create" );
						fsr3Dispatch = (delegate* unmanaged< nint, DispatchInfo*, int >)Export( "BorealisFsr3Dispatch" );
						fsr3Destroy = (delegate* unmanaged< nint, void >)Export( "BorealisFsr3Destroy" );
						dlssInstanceExtensions = (delegate* unmanaged< byte*, int, int >)Export( "BorealisDlssInstanceExtensions" );
						dlssDeviceExtensions = (delegate* unmanaged< ulong, ulong, ulong, byte*, int, int >)Export( "BorealisDlssDeviceExtensions" );
						dlssCreate = (delegate* unmanaged< int, int, nint >)Export( "BorealisDlssCreate" );
						dlssDispatch = (delegate* unmanaged< nint, DispatchInfo*, int >)Export( "BorealisDlssDispatch" );
						dlssDestroy = (delegate* unmanaged< nint, void >)Export( "BorealisDlssDestroy" );

						var caps = (delegate* unmanaged< int >)Optional( "BorealisUpscalersCaps" );
						features = caps != null ? (UpscalerFeatures)caps() : UpscalerFeatures.Fsr3 | UpscalerFeatures.Dlss;
						dlssCreateEx = (delegate* unmanaged< DlssCreateInfo*, nint >)Optional( "BorealisDlssCreateEx" );
						dlssOptimal = (delegate* unmanaged< uint, uint, int, DlssOptimal*, int >)Optional( "BorealisDlssOptimalSettings" );
						dlssDescribe = (delegate* unmanaged< byte*, int, int >)Optional( "BorealisDlssDescribe" );
						unload = (delegate* unmanaged< void >)Optional( "BorealisUpscalersUnload" );
						if ( dlssCreateEx == null || dlssOptimal == null ) features &= ~UpscalerFeatures.DlssOptions;
					}
					catch ( EntryPointNotFoundException )
					{
						NativeLibrary.Free( handle );
						continue;
					}

					library = handle;
					LibraryPath = path;
					return true;
				}

			return false;
		}
	}

	static IEnumerable<string> Candidates()
	{
		if ( !string.IsNullOrEmpty( Directory ) ) yield return Directory;
		for ( var dir = new DirectoryInfo( AppContext.BaseDirectory ); dir is not null; dir = dir.Parent )
		{
			yield return Path.Combine( dir.FullName, EngineFolders.Native );

			// Beside the engine: a Steam install's base directory is the game folder itself, not bin/managed
			yield return Path.Combine( dir.FullName, "bin", EngineFolders.Native );
			yield return EngineFolders.NativeIn( Path.Combine( dir.FullName, "game" ) );
		}
	}

	[UnmanagedCallersOnly]
	static void OnMessage( int severity, byte* text )
	{
		try
		{
			Message?.Invoke( severity, Marshal.PtrToStringUTF8( (nint)text ) );
		}
		catch
		{
			// Nothing may escape into native code
		}
	}

	/// <summary>Optional Vulkan instance extensions requested by DLSS. Empty when the library is unavailable.</summary>
	public static IReadOnlyList<string> DlssInstanceExtensions()
	{
		if ( !Load() ) return [];
		return Names( ( p, n ) => dlssInstanceExtensions( p, n ) );
	}

	/// <summary>Optional Vulkan device extensions requested by DLSS for this adapter.</summary>
	public static IReadOnlyList<string> DlssDeviceExtensions( nint instance, nint physicalDevice )
	{
		if ( !Load() ) return [];
		var loader = (ulong)Device.LoaderProcAddr;
		return Names( ( p, n ) => dlssDeviceExtensions( (ulong)instance, loader, (ulong)physicalDevice, p, n ) );
	}

	delegate int NameQuery( byte* names, int capacity );

	static string Text( NameQuery query )
	{
		var needed = query( null, 0 );
		if ( needed <= 1 ) return "";
		var buffer = new byte[needed];
		fixed ( byte* p = buffer ) query( p, needed );
		return System.Text.Encoding.UTF8.GetString( buffer, 0, needed - 1 );
	}

	static IReadOnlyList<string> Names( NameQuery query )
	{
		var needed = query( null, 0 );
		if ( needed <= 1 ) return [];
		var buffer = new byte[needed];
		fixed ( byte* p = buffer ) query( p, needed );
		return System.Text.Encoding.UTF8.GetString( buffer, 0, needed - 1 ).Split( '\n', StringSplitOptions.RemoveEmptyEntries );
	}

	readonly Device gpu;
	nint context;

	/// <summary>Which upscaler it is.</summary>
	public TemporalUpscalerKind Kind { get; }

	/// <summary>The size frames are rendered at.</summary>
	public (int Width, int Height) RenderSize { get; }

	/// <summary>The size they're upscaled to.</summary>
	public (int Width, int Height) DisplaySize { get; }

	/// <summary>How a DLSS context was made; <see cref="DlssOptions.Default"/> where the library doesn't take options.</summary>
	public DlssOptions Options { get; }

	TemporalUpscaler( Device gpu, TemporalUpscalerKind kind, nint context, (int, int) render, (int, int) display, DlssOptions options )
	{
		this.gpu = gpu;
		this.context = context;
		Kind = kind;
		RenderSize = render;
		DisplaySize = display;
		Options = options;
	}

	/// <summary>
	/// Checks library availability and adapter requirements. DLSS requires an NVIDIA GPU and FidelityFX requires device-local memory the host cannot map.
	/// The native library can still reject context creation.
	/// </summary>
	public static bool Supports( Device gpu, TemporalUpscalerKind kind ) => Load() && (kind == TemporalUpscalerKind.Dlss
		? (features & UpscalerFeatures.Dlss) != 0 && gpu.Adapter.VendorId == 0x10DE
		: (features & UpscalerFeatures.Fsr3) != 0 && gpu.Adapter.HostHiddenMemory);

	/// <summary>Whether DLSS on this device takes <see cref="DlssOptions"/> and any render scale.</summary>
	public static bool SupportsDlssOptions( Device gpu ) => Supports( gpu, TemporalUpscalerKind.Dlss ) && (features & UpscalerFeatures.DlssOptions) != 0;

	/// <summary>Whether DLSS on this device sharpens by <see cref="Frame.Sharpness"/> (NVIDIA Image Scaling).</summary>
	public static bool SupportsDlssSharpening( Device gpu ) => Supports( gpu, TemporalUpscalerKind.Dlss ) && (features & UpscalerFeatures.DlssSharpening) != 0;

	// Under loadLock: the library loads Vulkan from one device at a time
	static bool LoadFor( Device gpu )
	{
		if ( loadedFor == gpu ) return true;

		// Contexts live on another device; after Unload they hold nothing and another device may load
		if ( live > 0 && loadedFor is not null ) return false;
		var native = gpu.Native;
		var info = new DeviceInfo { Instance = (ulong)native.Instance, PhysicalDevice = (ulong)native.PhysicalDevice, Device = (ulong)native.Device, GetInstanceProcAddr = (ulong)native.GetInstanceProcAddr };
		if ( load( &info, &OnMessage ) == 0 ) return false;
		loadedFor = gpu;
		return true;
	}

	/// <summary>
	/// Before <paramref name="gpu"/> is destroyed: where the library can (Borealis.Dlss), what its contexts hold goes and the
	/// vendor library shuts down on the device, which NGX must do while the device is there. Contexts still undisposed
	/// record nothing after. The GPU must be done with what they recorded.
	/// </summary>
	public static void Unload( Device gpu )
	{
		lock ( loadLock )
		{
			if ( library == 0 || loadedFor != gpu ) return;
			if ( unload != null ) unload();
			loadedFor = null;
		}
	}

	/// <summary>
	/// NVIDIA's render size for a DLSS quality mode at a display size (<c>NGX_DLSS_GET_OPTIMAL_SETTINGS</c>), where the
	/// library offers it: false if it doesn't, or the GPU doesn't have the mode.
	/// </summary>
	public static bool TryGetOptimalRenderSize( Device gpu, DlssMode mode, (int Width, int Height) display, out (int Width, int Height) render )
	{
		render = default;
		if ( mode == DlssMode.Auto || display.Width < 1 || display.Height < 1 || !SupportsDlssOptions( gpu ) ) return false;

		lock ( loadLock )
		{
			if ( !LoadFor( gpu ) ) return false;
			DlssOptimal optimal;
			if ( dlssOptimal( (uint)display.Width, (uint)display.Height, (int)mode, &optimal ) == 0 || optimal.RenderWidth == 0 || optimal.RenderHeight == 0 ) return false;
			render = ((int)optimal.RenderWidth, (int)optimal.RenderHeight);
			return true;
		}
	}

	/// <summary>
	/// Creates a context for the given render and display sizes. Returns null if unsupported, if native creation fails (see
	/// <see cref="Message"/>), or while another device's contexts are live: the library works on one device at a time.
	/// </summary>
	public static TemporalUpscaler Create( Device gpu, TemporalUpscalerKind kind, (int Width, int Height) render, (int Width, int Height) display ) =>
		Create( gpu, kind, render, display, DlssOptions.Default );

	/// <summary>
	/// The same, with DLSS made as <paramref name="options"/> asks where the library takes them (<see cref="SupportsDlssOptions"/>).
	/// </summary>
	public static TemporalUpscaler Create( Device gpu, TemporalUpscalerKind kind, (int Width, int Height) render, (int Width, int Height) display, DlssOptions options )
	{
		if ( render.Width < 1 || render.Height < 1 || display.Width < 1 || display.Height < 1 || !Supports( gpu, kind ) ) return null;

		// Made and destroyed under the lock, so the library's device can't change between loading it and making the context
		lock ( loadLock )
		{
			if ( !LoadFor( gpu ) ) return null;

			nint made;
			if ( kind == TemporalUpscalerKind.Fsr3 )
			{
				made = fsr3Create( (uint)render.Width, (uint)render.Height, (uint)display.Width, (uint)display.Height, 1, 1 );
				options = DlssOptions.Default;
			}
			else if ( (features & UpscalerFeatures.DlssOptions) != 0 )
			{
				var info = new DlssCreateInfo
				{
					StructSize = (uint)sizeof( DlssCreateInfo ),
					Quality = (int)options.Mode,
					Preset = Math.Clamp( options.Preset, 0, 15 ),
					RenderWidth = (uint)render.Width,
					RenderHeight = (uint)render.Height,
					DisplayWidth = (uint)display.Width,
					DisplayHeight = (uint)display.Height,
				};
				made = dlssCreateEx( &info );
			}
			else
			{
				made = dlssCreate( 1, 1 );
				options = DlssOptions.Default;
			}

			if ( made == 0 ) return null;
			live++;
			return new TemporalUpscaler( gpu, kind, made, render, display, options );
		}
	}

	/// <summary>Contexts made and not yet disposed, all on one device, for tests.</summary>
	internal static int LiveContexts
	{
		get
		{
			lock ( loadLock ) return live;
		}
	}

	/// <summary>
	/// The jitter sequence's length: FSR3's (<c>ffxFsr3UpscalerGetJitterPhaseCount</c>, 8 * (display / render)², truncated)
	/// or DLSS's as Source 2's device has it (8 * ⌈(display / render)²⌉).
	/// </summary>
	public int JitterPhaseCount
	{
		get
		{
			var ratio = (float)DisplaySize.Width / RenderSize.Width;
			return Math.Max( 1, Kind == TemporalUpscalerKind.Fsr3 ? (int)(8.0f * MathF.Pow( ratio, 2.0f )) : 8 * (int)MathF.Ceiling( ratio * ratio ) );
		}
	}

	/// <summary>The jitter of phase <paramref name="index"/>, in pixels within ±0.5: Halton (2, 3) from index 1, as both have it.</summary>
	public (float X, float Y) Jitter( int index )
	{
		var count = JitterPhaseCount;
		var i = index % count + 1;
		return (Halton( i, 2 ) - 0.5f, Halton( i, 3 ) - 0.5f);
	}

	static float Halton( int index, int radix )
	{
		float f = 1, result = 0;
		for ( var i = index; i > 0; i /= radix )
		{
			f /= radix;
			result += f * (i % radix);
		}

		return result;
	}

	/// <summary>One frame's upscale settings.</summary>
	public struct Frame
	{
		/// <summary>This frame's jitter, in pixels.</summary>
		public float JitterX, JitterY;

		/// <summary>
		/// Sharpening, 0 to 1: 0 is off. FSR3's own; for DLSS, NVIDIA Image Scaling's NVSharpen where the library has it
		/// (<see cref="UpscalerFeatures.DlssSharpening"/>).
		/// </summary>
		public float Sharpness;

		/// <summary>Time since the last upscaled frame, in milliseconds.</summary>
		public float FrameTimeDeltaMs;

		/// <summary>The camera's near plane, in world units, and vertical field of view in radians.</summary>
		public float CameraNear, CameraFovVertical;

		/// <summary>Drop the history: a camera cut.</summary>
		public bool Reset;
	}

	/// <summary>
	/// Records an upscale from render-sized inputs to the display-sized storage texture and returns whether the library recorded it.
	/// Dispatch once per frame with at most three frames in flight because FSR3 retains its image views.
	/// </summary>
	public bool Dispatch( GraphicsContext context, TextureHandle color, TextureHandle depth, TextureHandle motionVectors, TextureHandle output, in Frame frame )
	{
		if ( this.context == 0 ) return false;

		// All in General: the library moves its inputs to the layout it samples them in and back
		context.PrepareNative( color, ImageLayout.General, false );
		context.PrepareNative( depth, ImageLayout.General, false );
		context.PrepareNative( motionVectors, ImageLayout.General, false );
		context.PrepareNative( output, ImageLayout.General, true );

		var info = new DispatchInfo
		{
			Color = ImageOf( color ),
			Depth = ImageOf( depth ),
			MotionVectors = ImageOf( motionVectors ),
			Output = ImageOf( output ),
			JitterX = frame.JitterX,
			JitterY = frame.JitterY,
			RenderWidth = (uint)RenderSize.Width,
			RenderHeight = (uint)RenderSize.Height,
			Sharpness = Kind == TemporalUpscalerKind.Fsr3 || (features & UpscalerFeatures.DlssSharpening) != 0 ? Math.Clamp( frame.Sharpness, 0.0f, 1.0f ) : 0,
			FrameTimeDeltaMs = frame.FrameTimeDeltaMs,
			CameraNear = frame.CameraNear,
			CameraFovVertical = frame.CameraFovVertical,
			Reset = frame.Reset ? 1 : 0,
		};

		var list = context.List;
		info.CommandBuffer = (ulong)list.BeginNative();
		try
		{
			return Kind == TemporalUpscalerKind.Fsr3 ? fsr3Dispatch( this.context, &info ) == 0 : dlssDispatch( this.context, &info ) != 0;
		}
		finally
		{
			list.EndNative();
		}
	}

	Image ImageOf( TextureHandle texture )
	{
		var native = gpu.NativeOf( texture );
		return new Image { Handle = native.Image, View = native.View, Format = native.Format, Width = (uint)native.Width, Height = (uint)native.Height };
	}

	/// <summary>Free the upscaler's context and images. The GPU must be done with what it recorded.</summary>
	public void Dispose()
	{
		lock ( loadLock )
		{
			if ( context == 0 ) return;
			if ( Kind == TemporalUpscalerKind.Fsr3 ) fsr3Destroy( context );
			else dlssDestroy( context );
			context = 0;
			live--;
		}
	}
}
