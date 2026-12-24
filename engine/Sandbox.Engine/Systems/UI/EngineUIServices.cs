using System.Runtime.CompilerServices;
using Sandbox.Engine;
using Sandbox.Rendering;
using Sandbox.UI;

namespace Sandbox;

[SkipHotload]
internal static class EngineUIServices
{
	[System.Diagnostics.CodeAnalysis.SuppressMessage( "Usage", "CA2255", Justification = "Installs engine implementations before the independent service tiers are used by game or editor code." )]
	[ModuleInitializer]
	internal static void Initialize()
	{
		UIContext.GetCurrent = static () => GlobalContext.Current;
		UIContext.GetGame = static () => GlobalContext.Game;
		UIContext.GetMenu = static () => GlobalContext.Menu;
		UIHost.CreateCommands = static name => new CommandList( name );
		UIHost.BeginTexturePaint = static ( texture, device ) => new TexturePaintContext( texture, (RenderBackend)device ).Begin();
		UIHost.FrameCount = static () => Application.FrameCount;
		UIHost.IsHeadless = static () => Application.IsHeadless;
		UIHost.GraphicsAvailable = static () => Graphics.IsAvailable;
		UIHost.IsMenu = static () => Game.IsMenu;
		UIHost.IsHandheld = static () => Game.IsRunningOnHandheld;
		UIHost.ScreenSize = static () => Screen.Size;
		UIHost.DrawAttributes = static () => Graphics.Attributes;
		UIHost.AssertRenderBlock = Graphics.AssertRenderBlock;
		UIHost.FinishDrawing = static () => Graphics.Backend.FinishDrawing();
		UIHost.UploadContext = static () => Graphics.Backend.UploadContext;
		UIHost.Cookies = static () => Game.Cookies;
		UIHost.ConfigFileSystem = static () => EngineFileSystem.Config;
		UIHost.JsonOptions = static () => PanelAppJsonContext.WithFallback;
		UIHost.OpenUrl = static url => Game.Overlay.OpenUrl( url );
		UIHost.RegisterEvents = Event.Register;
		UIHost.UnregisterEvents = Event.Unregister;
		UIHost.Translate = LanguageContainer.GetUiPhrase;
		UIHost.WindowCookies = static panel => SurfaceWindow.FromPanel( panel )?.ControlCookies;
		UIHost.IsInWindow = static panel => SurfaceWindow.FromPanel( panel ) is not null;
		UIHost.CapturedDelta = static surface => PanelWindows.CaptureWindow is { } window && window.Surface == surface ? window.ToSurface( PanelWindows.CaptureDelta ) : null;
		UIHost.StartDrag = StartDrag;
		UIHost.MousePosition = static () => Mouse.Position;
		UIHost.MouseDelta = static () => Mouse.Delta;
		UIHost.MouseVelocity = static () => Mouse.Velocity;
		UIHost.ClosePopups = static panel => { IMenuDll.Current?.ClosePopups( panel ); IGameInstanceDll.Current?.ClosePopups( panel ); };
		UIHost.SetCursor = static name => Mouse.CursorType = name;
		UIHost.AdvanceVirtualCursor = AdvanceVirtualCursor;
		UIHost.VirtualCursorButtons = VirtualCursorButtons;
	}

	static void AdvanceVirtualCursor()
	{
		if ( !Input.EnableVirtualCursor || Input.CurrentController is not { } controller ) return;
		var moveX = controller.GetAxis( GameControllerAxis.LeftX );
		var moveY = controller.GetAxis( GameControllerAxis.LeftY );
		if ( MathF.Abs( moveX ) > 0 || MathF.Abs( moveY ) > 0 )
		{
			var screen = Screen.Size;
			var min = MathF.Min( screen.x, screen.y );
			Mouse.Position += new Vector2( moveX * min, moveY * min ) * Preferences.ControllerAnalogSpeed * RealTime.Delta;
		}
	}

	static (bool Left, Vector2 Wheel) VirtualCursorButtons()
	{
		if ( !Input.EnableVirtualCursor || Input.CurrentController is not { } controller ) return default;
		return (InputRouter.IsButtonDown( GamepadCode.A ), new Vector2( controller.GetAxis( GameControllerAxis.RightX, 0 ), controller.GetAxis( GameControllerAxis.RightY, 0 ) ) * 0.5f);
	}

	static DropAction StartDrag( Panel panel, List<string> files, string text )
	{
		var root = panel?.FindRootPanel();
		var window = PanelWindows.All.FirstOrDefault( x => x.Surface.Root == root );
		if ( window is not null ) window.AllowNestedFrame = true;
		try
		{
			return (DropAction)Borealis.Sdl.SdlApi.BeginExternalDrag( window?.Handle ?? IntPtr.Zero, string.Join( '\n', files ), text ?? "" );
		}
		finally
		{
			if ( window is not null ) window.AllowNestedFrame = false;
		}
	}
}
