using Sdl = Borealis.Sdl.SdlApi;
using NativeEngine;
using Sandbox.Engine;
using System;
using System.Reflection;
using System.Runtime.InteropServices;

namespace EngineTests;

[TestClass, DoNotParallelize]
public unsafe class SdlGamepadsTests
{
	static int initializes, quits, mappings;
	static bool failInit, failMappings;

	[TestMethod]
	public void InitializationRetriesWithoutAcquiringTheSubsystemTwice()
	{
		var init = Sdl.Calls.InitSubSystem;
		var quit = Sdl.Calls.QuitSubSystem;
		var load = Sdl.Calls.AddGamepadMappingsFromFile;
		var joystick = Sdl.Calls.SetJoystickEventsEnabled;
		var gamepad = Sdl.Calls.SetGamepadEventsEnabled;
		var headless = Application.IsHeadless;
		var mainThread = ThreadSafe.IsMainThread;
		ThreadSafe.MarkMainThread();
		try
		{
			Sdl.Calls.InitSubSystem = &Init;
			Sdl.Calls.QuitSubSystem = &Quit;
			Sdl.Calls.AddGamepadMappingsFromFile = &Mappings;
			Sdl.Calls.SetJoystickEventsEnabled = &Events;
			Sdl.Calls.SetGamepadEventsEnabled = &Events;
			initializes = quits = mappings = 0;
			SetHeadless( true );
			SdlGamepads.Initialize();
			Assert.AreEqual( 0, initializes );
			SetHeadless( false );
			failInit = true;
			SdlGamepads.Initialize();
			SdlGamepads.Shutdown();
			Assert.AreEqual( 0, quits );
			failInit = false;
			failMappings = true;
			SdlGamepads.Initialize();
			failMappings = false;
			SdlGamepads.Initialize();
			SdlGamepads.Initialize();
			Assert.AreEqual( 2, initializes );
			Assert.AreEqual( 2, mappings );
			SdlGamepads.Shutdown();
			SdlGamepads.Shutdown();
			Assert.AreEqual( 1, quits );
		}
		finally
		{
			SdlGamepads.Shutdown();
			Sdl.Calls.InitSubSystem = init;
			Sdl.Calls.QuitSubSystem = quit;
			Sdl.Calls.AddGamepadMappingsFromFile = load;
			Sdl.Calls.SetJoystickEventsEnabled = joystick;
			Sdl.Calls.SetGamepadEventsEnabled = gamepad;
			SetHeadless( headless );
			typeof( ThreadSafe ).GetField( "isMainThread", BindingFlags.NonPublic | BindingFlags.Static ).SetValue( null, mainThread );
		}
	}

	static void SetHeadless( bool value ) => typeof( Application ).GetProperty( nameof( Application.IsHeadless ) ).SetValue( null, value );
	[UnmanagedCallersOnly] static byte Init( uint flags ) { initializes++; return failInit ? (byte)0 : (byte)1; }
	[UnmanagedCallersOnly] static void Quit( uint flags ) => quits++;
	[UnmanagedCallersOnly] static int Mappings( byte* path ) { mappings++; return failMappings ? -1 : 0; }
	[UnmanagedCallersOnly] static void Events( byte enabled ) { }
}
