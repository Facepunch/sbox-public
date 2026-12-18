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

/// <summary>
/// Records FSR3 or DLSS into the frame's command list using the engine's native upscaler library.
/// Each context has fixed render and display sizes and expects HDR colour and reverse-Z depth.
/// </summary>
public sealed unsafe class TemporalUpscaler : IDisposable
{
	const string LibraryName = "borealis_upscalers";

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
	struct DispatchInfo
	{
		public ulong CommandBuffer;
		public Image Color, Depth, MotionVectors, Output;
		public float JitterX, JitterY;
		public uint RenderWidth, RenderHeight;
		public float Sharpness, FrameTimeDeltaMs, CameraNear, CameraFar, CameraFovVertical;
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
	static delegate* unmanaged< ulong, ulong, int > dlssSupported;
	static delegate* unmanaged< int, int, nint > dlssCreate;
	static delegate* unmanaged< nint, DispatchInfo*, int > dlssDispatch;
	static delegate* unmanaged< nint, void > dlssDestroy;

	// The device the library loaded Vulkan from: one at a time, kept while contexts made on it are live (each destroys its
	// images through it). Under loadLock
	static Device loadedFor;
	static int live;

	/// <summary>Where the library's messages go: severity (0 information, 1 warning, 2 error) and text.</summary>
	public static Action<int, string> Message { get; set; }

	/// <summary>Where to look first for the library; the engine's native folder beside the application otherwise.</summary>
	public static string Directory { get; set; }

	/// <summary>Whether the library is there to call (Windows builds have it).</summary>
	public static bool Available => Load();

	static bool Load()
	{
		lock ( loadLock )
		{
			if ( tried ) return library != 0;
			tried = true;
			foreach ( var directory in Candidates() )
			{
				var path = Path.Combine( directory, EngineFolders.Library( LibraryName ) );
				if ( !File.Exists( path ) || !NativeLibrary.TryLoad( path, out var handle ) ) continue;

				nint Export( string name ) => NativeLibrary.GetExport( handle, name );
				try
				{
					load = (delegate* unmanaged< DeviceInfo*, delegate* unmanaged< int, byte*, void >, int >)Export( "BorealisUpscalersLoad" );
					fsr3Create = (delegate* unmanaged< uint, uint, uint, uint, int, int, nint >)Export( "BorealisFsr3Create" );
					fsr3Dispatch = (delegate* unmanaged< nint, DispatchInfo*, int >)Export( "BorealisFsr3Dispatch" );
					fsr3Destroy = (delegate* unmanaged< nint, void >)Export( "BorealisFsr3Destroy" );
					dlssInstanceExtensions = (delegate* unmanaged< byte*, int, int >)Export( "BorealisDlssInstanceExtensions" );
					dlssDeviceExtensions = (delegate* unmanaged< ulong, ulong, ulong, byte*, int, int >)Export( "BorealisDlssDeviceExtensions" );
					dlssSupported = (delegate* unmanaged< ulong, ulong, int >)Export( "BorealisDlssSupported" );
					dlssCreate = (delegate* unmanaged< int, int, nint >)Export( "BorealisDlssCreate" );
					dlssDispatch = (delegate* unmanaged< nint, DispatchInfo*, int >)Export( "BorealisDlssDispatch" );
					dlssDestroy = (delegate* unmanaged< nint, void >)Export( "BorealisDlssDestroy" );
				}
				catch ( EntryPointNotFoundException )
				{
					NativeLibrary.Free( handle );
					continue;
				}

				library = handle;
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
			yield return EngineFolders.NativeIn( dir.FullName );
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

	TemporalUpscaler( Device gpu, TemporalUpscalerKind kind, nint context, (int, int) render, (int, int) display )
	{
		this.gpu = gpu;
		this.context = context;
		Kind = kind;
		RenderSize = render;
		DisplaySize = display;
	}

	/// <summary>
	/// Checks library availability and adapter requirements. DLSS requires an NVIDIA GPU and FidelityFX requires device-local memory the host cannot map.
	/// The native library can still reject context creation.
	/// </summary>
	public static bool Supports( Device gpu, TemporalUpscalerKind kind ) => Load() && (kind == TemporalUpscalerKind.Dlss ? SupportsDlss( gpu ) : gpu.Adapter.HostHiddenMemory);

	// Settings can query this every frame. Ask NGX once per device, including on non-RTX NVIDIA adapters.
	static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Device, DlssCapability> dlssCapabilities = new();
	sealed record DlssCapability( bool Supported );

	static bool SupportsDlss( Device gpu ) => gpu.Adapter.VendorId == 0x10DE && dlssCapabilities.GetValue( gpu,
		static device => new DlssCapability( dlssSupported( (ulong)device.Native.Instance, (ulong)device.Native.PhysicalDevice ) != 0 ) ).Supported;

	/// <summary>
	/// Creates a context for the given render and display sizes. Returns null if unsupported, if native creation fails (see
	/// <see cref="Message"/>), or while another device's contexts are live: the library works on one device at a time.
	/// </summary>
	public static TemporalUpscaler Create( Device gpu, TemporalUpscalerKind kind, (int Width, int Height) render, (int Width, int Height) display )
	{
		if ( render.Width < 1 || render.Height < 1 || display.Width < 1 || display.Height < 1 || !Supports( gpu, kind ) ) return null;

		// Made and destroyed under the lock, so the library's device can't change between loading it and making the context
		lock ( loadLock )
		{
			if ( loadedFor != gpu )
			{
				if ( live > 0 ) return null;
				var native = gpu.Native;
				var info = new DeviceInfo { Instance = (ulong)native.Instance, PhysicalDevice = (ulong)native.PhysicalDevice, Device = (ulong)native.Device, GetInstanceProcAddr = (ulong)native.GetInstanceProcAddr };
				if ( load( &info, &OnMessage ) == 0 ) return null;
				loadedFor = gpu;
			}

			var made = kind == TemporalUpscalerKind.Fsr3
				? fsr3Create( (uint)render.Width, (uint)render.Height, (uint)display.Width, (uint)display.Height, 1, 1 )
				: dlssCreate( 1, 1 );
			if ( made == 0 ) return null;
			live++;
			return new TemporalUpscaler( gpu, kind, made, render, display );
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

		/// <summary>FSR3's sharpening, 0 to 1: 0 is off. DLSS has none.</summary>
		public float Sharpness;

		/// <summary>Time since the last upscaled frame, in milliseconds.</summary>
		public float FrameTimeDeltaMs;

		/// <summary>The camera's near and far planes, in world units, and vertical field of view in radians.</summary>
		public float CameraNear, CameraFar, CameraFovVertical;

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
			Sharpness = Kind == TemporalUpscalerKind.Fsr3 ? frame.Sharpness : 0,
			FrameTimeDeltaMs = frame.FrameTimeDeltaMs,
			CameraNear = frame.CameraNear,
			CameraFar = frame.CameraFar,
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
