using Sdl = Borealis.Sdl.SdlApi;
using NativeEngine;
using System;
using System.Runtime.InteropServices;

namespace EngineTests;

[TestClass, DoNotParallelize]
public unsafe class ControllerTests
{
	static bool connected, sensorSupported, succeeds;
	static int calls, sensorReads;
	static long lastSensor;
	static (ushort, ushort, uint) rumble;

	[TestMethod]
	public void SensorFailureNeverReturnsPartialData() => WithController( controller =>
	{
		Assert.AreEqual( new Vector3( 1, 2, 3 ), controller.Accelerometer );
		Assert.AreEqual( (long)Sdl.SensorType.Accelerometer, lastSensor );
		Assert.AreEqual( new Angles( 1, 2, 3 ), controller.Gyroscope );
		Assert.AreEqual( (long)Sdl.SensorType.Gyroscope, lastSensor );
		succeeds = false;
		Assert.AreEqual( Vector3.Zero, controller.Accelerometer );
		sensorSupported = false;
		var reads = sensorReads;
		Assert.AreEqual( Vector3.Zero, controller.Accelerometer );
		Assert.AreEqual( reads, sensorReads );
	} );

	[TestMethod]
	public void DisconnectedControllerDoesNotUseAStaleHandle() => WithController( controller =>
	{
		connected = false;
		calls = 0;
		Assert.AreEqual( Vector3.Zero, controller.Accelerometer );
		Assert.AreEqual( default( Angles ), controller.Gyroscope );
		controller.LEDColor = Color.Red;
		controller.StopAllHaptics();
		Assert.AreEqual( 0, calls );
	} );

	[TestMethod]
	public void LedAndRumbleUseSdlSuccessAndArgumentConventions() => WithController( controller =>
	{
		controller.LEDColor = Color.Red;
		var color = controller.LEDColor;
		succeeds = false;
		controller.LEDColor = Color.Blue;
		Assert.AreEqual( color, controller.LEDColor );
		succeeds = true;
		controller.LEDColor = Color.Blue;
		Assert.AreEqual( (Color32)Color.Blue, controller.LEDColor );
		controller.Rumble( 123, 456, 789 );
		Assert.AreEqual( ((ushort)123, (ushort)456, 789u), rumble );
		controller.RumbleTriggers( 456, 123, 987 );
		Assert.AreEqual( ((ushort)456, (ushort)123, 987u), rumble );
		controller.StopAllHaptics();
		Assert.AreEqual( ((ushort)0, (ushort)0, 0u), rumble );
	} );

	[TestMethod]
	[DataRow( 2, "Xbox" )]
	[DataRow( 3, "Xbox" )]
	[DataRow( 4, "PlayStation" )]
	[DataRow( 5, "PlayStation" )]
	[DataRow( 6, "PlayStation" )]
	[DataRow( 7, "Switch" )]
	[DataRow( 8, "Switch" )]
	[DataRow( 9, "Switch" )]
	[DataRow( 10, "Switch" )]
	[DataRow( 0, "Unknown" )]
	[DataRow( 99, "Unknown" )]
	public void GlyphFamiliesMatchSdlTypes( int type, string family ) => Assert.AreEqual( family, Controller.GetGlyphSet( (Sdl.GamepadType)type ).ToString() );

	static void WithController( Action<Controller> test )
	{
		var get = Sdl.Calls.GetGamepadFromID;
		var name = Sdl.Calls.GetGamepadName;
		var type = Sdl.Calls.GetRealGamepadType;
		var led = Sdl.Calls.SetGamepadLED;
		var vibrate = Sdl.Calls.RumbleGamepad;
		var triggers = Sdl.Calls.RumbleGamepadTriggers;
		var hasSensor = Sdl.Calls.GamepadHasSensor;
		var sensor = Sdl.Calls.GetGamepadSensorData;
		try
		{
			Sdl.Calls.GetGamepadFromID = &Get;
			Sdl.Calls.GetGamepadName = &Name;
			Sdl.Calls.GetRealGamepadType = &Type;
			Sdl.Calls.SetGamepadLED = &Led;
			Sdl.Calls.RumbleGamepad = &Rumble;
			Sdl.Calls.RumbleGamepadTriggers = &Rumble;
			Sdl.Calls.GamepadHasSensor = &HasSensor;
			Sdl.Calls.GetGamepadSensorData = &Sensor;
			connected = sensorSupported = succeeds = true;
			calls = sensorReads = 0;
			test( new Controller( 123 ) );
		}
		finally
		{
			Sdl.Calls.GetGamepadFromID = get;
			Sdl.Calls.GetGamepadName = name;
			Sdl.Calls.GetRealGamepadType = type;
			Sdl.Calls.SetGamepadLED = led;
			Sdl.Calls.RumbleGamepad = vibrate;
			Sdl.Calls.RumbleGamepadTriggers = triggers;
			Sdl.Calls.GamepadHasSensor = hasSensor;
			Sdl.Calls.GetGamepadSensorData = sensor;
		}
	}

	[UnmanagedCallersOnly] static nint Get( uint id ) => connected ? (IntPtr)123 : IntPtr.Zero;
	[UnmanagedCallersOnly] static byte* Name( nint gamepad ) => default;
	[UnmanagedCallersOnly] static int Type( nint gamepad ) => (int)Sdl.GamepadType.PS5;
	[UnmanagedCallersOnly] static byte Led( nint gamepad, byte r, byte g, byte b ) { calls++; return succeeds ? (byte)1 : (byte)0; }
	[UnmanagedCallersOnly] static byte Rumble( nint gamepad, ushort left, ushort right, uint duration ) { calls++; rumble = (left, right, duration); return succeeds ? (byte)1 : (byte)0; }
	[UnmanagedCallersOnly] static byte HasSensor( nint gamepad, int sensor ) { calls++; return sensorSupported ? (byte)1 : (byte)0; }
	[UnmanagedCallersOnly]
	static byte Sensor( nint gamepad, int sensor, nint data, int count )
	{
		calls++;
		sensorReads++;
		lastSensor = sensor;
		for ( var i = 0; i < count; i++ ) ((float*)data)[i] = i + 1;
		return succeeds ? (byte)1 : (byte)0;
	}
}
