using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace Borealis.Vulkan;

/// <summary>
/// Enables NVIDIA Aftermath before device creation and writes GPU crash dumps and decoded JSON under
/// <see cref="DeviceOptions.CrashDumpFolder"/>. Aftermath watches all Vulkan devices in the process.
/// </summary>
internal sealed unsafe class Aftermath
{
	const uint VersionApi = 0x215;
	const uint WatchedVulkan = 0x2;
	const uint DeferDebugInfoCallbacks = 0x1;
	const uint DescriptionApplicationName = 0x1, DescriptionApplicationVersion = 0x2;
	const uint DecoderAllInfo = 0x3FFF;
	const int StatusCollectingDataFailed = 2, StatusFinished = 4;

	static bool Succeeded( uint result ) => (result & 0xFFF00000) != 0xBAD00000;

	[StructLayout( LayoutKind.Sequential )]
	struct SpirvCode
	{
		public void* Data;
		public uint Size;
	}

	readonly delegate* unmanaged[Cdecl]< uint, uint, uint, delegate* unmanaged[Cdecl]< void*, uint, void*, void >, delegate* unmanaged[Cdecl]< void*, uint, void*, void >, delegate* unmanaged[Cdecl]< nint, void*, void >, void*, void*, uint > enableGpuCrashDumps;
	readonly delegate* unmanaged[Cdecl]< uint > disableGpuCrashDumps;
	readonly delegate* unmanaged[Cdecl]< int*, uint > getCrashDumpStatus;
	readonly delegate* unmanaged[Cdecl]< uint, void*, uint, nint*, uint > createDecoder;
	readonly delegate* unmanaged[Cdecl]< nint, uint > destroyDecoder;
	readonly delegate* unmanaged[Cdecl]< nint, uint, uint*, uint > getDescriptionSize;
	readonly delegate* unmanaged[Cdecl]< nint, uint, uint, byte*, uint > getDescription;
	readonly delegate* unmanaged[Cdecl]< nint, uint, uint, delegate* unmanaged[Cdecl]< ulong*, delegate* unmanaged[Cdecl]< void*, uint, void >, void*, void >, delegate* unmanaged[Cdecl]< ulong*, delegate* unmanaged[Cdecl]< void*, uint, void >, void*, void >, void*, void*, uint*, uint > generateJson;
	readonly delegate* unmanaged[Cdecl]< nint, uint, byte*, uint > getJson;
	readonly delegate* unmanaged[Cdecl]< uint, SpirvCode*, ulong*, uint > getShaderHashSpirv;
	readonly delegate* unmanaged[Cdecl]< uint, void*, uint, ulong*, uint > getShaderDebugInfoIdentifier;

	// Each module's name by Aftermath's hash of its SPIR-V, and the SPIR-V itself with -gpu_diagnostics (for the decoder's
	// source-level detail; without it only the names are kept)
	readonly Dictionary<ulong, (string Name, byte[] Spirv)> shaders = new();
	readonly Dictionary<(ulong, ulong), byte[]> debugInfo = new();
	readonly object shaderLock = new();
	readonly object dumpLock = new();
	readonly List<string> crashShaderNames = new();
	ulong? faultedShaderHash;
	string faultedShaderName;
	readonly List<string> written = new();
	readonly string dumpFolder;
	readonly string applicationName;
	bool keepSpirv;
	GCHandle self;

	static Aftermath process;
	static readonly object processLock = new();

	/// <summary>
	/// Aftermath for the process, turned on the first time it's asked for on an NVIDIA GPU (before the device is made), or
	/// null: not NVIDIA, no library, or it wouldn't start. <paramref name="why"/> says why not.
	/// </summary>
	public static Aftermath ForProcess( uint vendorId, string dumpFolder, string applicationName, bool keepSpirv, out string why )
	{
		why = null;
		lock ( processLock )
		{
			if ( process is { } running )
			{
				running.keepSpirv |= keepSpirv;
				return running;
			}

			if ( vendorId != 0x10DE )
			{
				why = "not an NVIDIA GPU";
				return null;
			}

			if ( Environment.GetEnvironmentVariable( "NV_AFTERMATH_FORCE_OFF" ) == "1" )
			{
				why = "NV_AFTERMATH_FORCE_OFF is set";
				return null;
			}

			if ( !TryLoad( out var library ) )
			{
				why = "the Aftermath library (GFSDK_Aftermath_Lib.x64) isn't installed";
				return null;
			}

			var aftermath = new Aftermath( library, dumpFolder, applicationName ) { keepSpirv = keepSpirv };
			if ( aftermath.Enable() is { } failed )
			{
				why = failed;
				return null;
			}

			return process = aftermath;
		}
	}

	static bool TryLoad( out nint library )
	{
		var name = OperatingSystem.IsWindows() ? "GFSDK_Aftermath_Lib.x64.dll" : "libGFSDK_Aftermath_Lib.x64.so";
		if ( NativeLibrary.TryLoad( name, out library ) ) return true;

		// The managed assemblies are in game/bin/managed; native libraries beside the engine's
		var platform = OperatingSystem.IsWindows() ? "win64" : "linuxsteamrt64";
		var beside = System.IO.Path.Combine( AppContext.BaseDirectory, "..", platform, name );
		return NativeLibrary.TryLoad( beside, out library );
	}

	Aftermath( nint library, string dumpFolder, string applicationName )
	{
		this.dumpFolder = dumpFolder;
		this.applicationName = string.IsNullOrEmpty( applicationName ) ? "sbox" : applicationName;
		nint Need( string name ) => NativeLibrary.GetExport( library, name );
		enableGpuCrashDumps = (delegate* unmanaged[Cdecl]< uint, uint, uint, delegate* unmanaged[Cdecl]< void*, uint, void*, void >, delegate* unmanaged[Cdecl]< void*, uint, void*, void >, delegate* unmanaged[Cdecl]< nint, void*, void >, void*, void*, uint >)Need( "GFSDK_Aftermath_EnableGpuCrashDumps" );
		disableGpuCrashDumps = (delegate* unmanaged[Cdecl]< uint >)Need( "GFSDK_Aftermath_DisableGpuCrashDumps" );
		getCrashDumpStatus = (delegate* unmanaged[Cdecl]< int*, uint >)Need( "GFSDK_Aftermath_GetCrashDumpStatus" );
		createDecoder = (delegate* unmanaged[Cdecl]< uint, void*, uint, nint*, uint >)Need( "GFSDK_Aftermath_GpuCrashDump_CreateDecoder" );
		destroyDecoder = (delegate* unmanaged[Cdecl]< nint, uint >)Need( "GFSDK_Aftermath_GpuCrashDump_DestroyDecoder" );
		getDescriptionSize = (delegate* unmanaged[Cdecl]< nint, uint, uint*, uint >)Need( "GFSDK_Aftermath_GpuCrashDump_GetDescriptionSize" );
		getDescription = (delegate* unmanaged[Cdecl]< nint, uint, uint, byte*, uint >)Need( "GFSDK_Aftermath_GpuCrashDump_GetDescription" );
		generateJson = (delegate* unmanaged[Cdecl]< nint, uint, uint, delegate* unmanaged[Cdecl]< ulong*, delegate* unmanaged[Cdecl]< void*, uint, void >, void*, void >, delegate* unmanaged[Cdecl]< ulong*, delegate* unmanaged[Cdecl]< void*, uint, void >, void*, void >, void*, void*, uint*, uint >)Need( "GFSDK_Aftermath_GpuCrashDump_GenerateJSON" );
		getJson = (delegate* unmanaged[Cdecl]< nint, uint, byte*, uint >)Need( "GFSDK_Aftermath_GpuCrashDump_GetJSON" );
		getShaderHashSpirv = (delegate* unmanaged[Cdecl]< uint, SpirvCode*, ulong*, uint >)Need( "GFSDK_Aftermath_GetShaderHashSpirv" );
		getShaderDebugInfoIdentifier = (delegate* unmanaged[Cdecl]< uint, void*, uint, ulong*, uint >)Need( "GFSDK_Aftermath_GetShaderDebugInfoIdentifier" );
	}

	string Enable()
	{
		self = GCHandle.Alloc( this );
		var result = enableGpuCrashDumps( VersionApi, WatchedVulkan, DeferDebugInfoCallbacks, &OnCrashDump, &OnShaderDebugInfo, &OnDescription, null, (void*)GCHandle.ToIntPtr( self ) );
		if ( Succeeded( result ) ) return null;
		self.Free();
		return $"GFSDK_Aftermath_EnableGpuCrashDumps returned 0x{result:X}";
	}

	static Aftermath From( void* user ) => GCHandle.FromIntPtr( (nint)user ).Target as Aftermath;

	/// <summary>
	/// Note a shader module the device made: its name, by the hash Aftermath's dump names it with. Once per module, on the
	/// thread making it.
	/// </summary>
	public void AddShader( ReadOnlySpan<byte> spirv, string name )
	{
		ulong hash;
		fixed ( byte* code = spirv )
		{
			var shader = new SpirvCode { Data = code, Size = (uint)spirv.Length };
			if ( !Succeeded( getShaderHashSpirv( VersionApi, &shader, &hash ) ) ) return;
		}

		lock ( shaderLock )
		{
			if ( shaders.ContainsKey( hash ) ) return;
			shaders[hash] = (name ?? "", keepSpirv ? spirv.ToArray() : null);
		}
	}

	/// <summary>Wait until the driver has delivered the dump and it's been decoded, or 5 s: the dump comes on a driver thread some time after the loss is seen.</summary>
	public void WaitForCrashDump()
	{
		var deadline = Environment.TickCount64 + 5000;
		int status = 0;
		getCrashDumpStatus( &status );
		while ( status != StatusCollectingDataFailed && status != StatusFinished && Environment.TickCount64 < deadline )
		{
			Thread.Sleep( 50 );
			getCrashDumpStatus( &status );
		}
	}

	/// <summary>The shaders the decoded dump named, the faulted warp's first; none while a dump is still being decoded.</summary>
	public List<string> CrashShaderNames( out ulong? hash, out string name )
	{
		hash = null;
		name = null;
		if ( !Monitor.TryEnter( dumpLock ) ) return [];
		try
		{
			hash = faultedShaderHash;
			name = faultedShaderName;
			return [.. crashShaderNames];
		}
		finally { Monitor.Exit( dumpLock ); }
	}

	/// <summary>The dump files written.</summary>
	public List<string> WrittenDumps()
	{
		lock ( written ) return [.. written];
	}

	[UnmanagedCallersOnly( CallConvs = [typeof( System.Runtime.CompilerServices.CallConvCdecl )] )]
	static void OnCrashDump( void* dump, uint size, void* user )
	{
		try { From( user )?.CrashDump( new ReadOnlySpan<byte>( dump, (int)size ) ); }
		catch ( Exception ) { }
	}

	[UnmanagedCallersOnly( CallConvs = [typeof( System.Runtime.CompilerServices.CallConvCdecl )] )]
	static void OnShaderDebugInfo( void* info, uint size, void* user )
	{
		try { From( user )?.ShaderDebugInfo( info, size ); }
		catch ( Exception ) { }
	}

	[UnmanagedCallersOnly( CallConvs = [typeof( System.Runtime.CompilerServices.CallConvCdecl )] )]
	static void OnDescription( nint addDescription, void* user )
	{
		try
		{
			if ( From( user ) is not { } aftermath ) return;
			var add = (delegate* unmanaged[Cdecl]< uint, byte*, void >)addDescription;
			fixed ( byte* name = Encoding.UTF8.GetBytes( aftermath.applicationName + "\0" ) ) add( DescriptionApplicationName, name );
			fixed ( byte* version = "2\0"u8 ) add( DescriptionApplicationVersion, version );
		}
		catch ( Exception ) { }
	}

	[UnmanagedCallersOnly( CallConvs = [typeof( System.Runtime.CompilerServices.CallConvCdecl )] )]
	static void OnShaderDebugInfoLookup( ulong* identifier, delegate* unmanaged[Cdecl]< void*, uint, void > set, void* user )
	{
		try
		{
			if ( From( user ) is not { } aftermath ) return;
			byte[] data;
			lock ( aftermath.shaderLock ) aftermath.debugInfo.TryGetValue( (identifier[0], identifier[1]), out data );
			if ( data is null ) return;
			fixed ( byte* p = data ) set( p, (uint)data.Length );
		}
		catch ( Exception ) { }
	}

	[UnmanagedCallersOnly( CallConvs = [typeof( System.Runtime.CompilerServices.CallConvCdecl )] )]
	static void OnShaderLookup( ulong* hash, delegate* unmanaged[Cdecl]< void*, uint, void > set, void* user )
	{
		try
		{
			if ( From( user ) is not { } aftermath ) return;
			(string Name, byte[] Spirv) shader;
			bool found;
			lock ( aftermath.shaderLock ) found = aftermath.shaders.TryGetValue( *hash, out shader );
			if ( !found ) return;
			if ( !aftermath.crashShaderNames.Contains( shader.Name ) ) aftermath.crashShaderNames.Add( shader.Name );
			if ( shader.Spirv is null ) return;
			fixed ( byte* p = shader.Spirv ) set( p, (uint)shader.Spirv.Length );
			aftermath.Write( $"shader-{*hash:x16}-{SafeName( shader.Name )}.spv", shader.Spirv );
		}
		catch ( Exception ) { }
	}

	void ShaderDebugInfo( void* info, uint size )
	{
		var id = stackalloc ulong[2];
		if ( !Succeeded( getShaderDebugInfoIdentifier( VersionApi, info, size, id ) ) ) return;
		var data = new ReadOnlySpan<byte>( info, (int)size ).ToArray();
		lock ( shaderLock ) debugInfo[(id[0], id[1])] = data;
		Write( $"shader-{id[0]:x16}-{id[1]:x16}.nvdbg", data );
	}

	void CrashDump( ReadOnlySpan<byte> dump )
	{
		lock ( dumpLock )
		{
			crashShaderNames.Clear();
			faultedShaderHash = null;
			faultedShaderName = null;
			nint decoder;
			fixed ( byte* p = dump )
			{
				if ( !Succeeded( createDecoder( VersionApi, p, (uint)dump.Length, &decoder ) ) ) return;
			}

			try
			{
				var name = applicationName;
				uint nameSize = 0;
				if ( Succeeded( getDescriptionSize( decoder, DescriptionApplicationName, &nameSize ) ) && nameSize > 0 )
				{
					var buffer = new byte[nameSize + 1];
					fixed ( byte* b = buffer )
					{
						if ( Succeeded( getDescription( decoder, DescriptionApplicationName, nameSize, b ) ) ) name = Marshal.PtrToStringUTF8( (nint)b ) ?? name;
					}
				}

				var dumpPath = Write( $"{SafeName( name )}_{{0}}.nv-gpudmp", dump, numbered: true );

				uint jsonSize = 0;
				var user = (void*)GCHandle.ToIntPtr( self );
				if ( !Succeeded( generateJson( decoder, DecoderAllInfo, 0, &OnShaderDebugInfoLookup, &OnShaderLookup, null, user, &jsonSize ) ) || jsonSize == 0 ) return;
				var json = new byte[jsonSize];
				fixed ( byte* j = json ) getJson( decoder, jsonSize, j );
				var text = Encoding.UTF8.GetString( json ).TrimEnd( '\0' );

				text = NameShaders( text );
				if ( dumpPath is not null ) Write( System.IO.Path.GetFileName( dumpPath ) + ".json", Encoding.UTF8.GetBytes( text ) );
			}
			finally
			{
				destroyDecoder( decoder );
			}
		}
	}

	/// <summary>
	/// Aftermath only knows the driver's names for shaders (<c>compute_02</c>): add our names beside them in the JSON, and
	/// list each shader it holds that we made, the faulted warp's first (the one the crash is tagged and grouped by).
	/// </summary>
	string NameShaders( string json )
	{
		var named = new StringBuilder( json );
		var names = new Dictionary<string, ulong>();
		string faulted;
		try { faulted = ReadShaderInfo( json, names ); }
		catch ( JsonException ) { return json; }

		foreach ( var (driverName, hash) in names )
		{
			if ( driverName == faulted ) faultedShaderHash = hash;
			string ours;
			lock ( shaderLock ) ours = shaders.TryGetValue( hash, out var shader ) ? shader.Name : null;
			if ( string.IsNullOrEmpty( ours ) ) continue;
			named.Replace( $"\"{driverName}\"", $"\"{driverName} [{SafeName( ours )}]\"" );

			if ( driverName == faulted )
			{
				faultedShaderName = ours;
				crashShaderNames.Remove( ours );
				crashShaderNames.Insert( 0, ours );
			}
			else if ( !crashShaderNames.Contains( ours ) ) crashShaderNames.Add( ours );
		}

		return named.ToString();
	}

	// Other warp sections also carry PCs. Only the faulted warp can identify the shader that was executing.
	internal static string ReadShaderInfo( string json, Dictionary<string, ulong> names )
	{
		using var document = JsonDocument.Parse( json );
		string faulted = null;
		Visit( document.RootElement, false );
		return faulted;

		void Visit( JsonElement element, bool inFaultedWarps )
		{
			if ( element.ValueKind == JsonValueKind.Array )
			{
				foreach ( var child in element.EnumerateArray() ) Visit( child, inFaultedWarps );
				return;
			}
			if ( element.ValueKind != JsonValueKind.Object ) return;

			if ( element.TryGetProperty( "Shader hash", out var hash ) && hash.ValueKind == JsonValueKind.Number
				&& hash.TryGetUInt64( out var value ) && element.TryGetProperty( "Shader name", out var name )
				&& name.ValueKind == JsonValueKind.String )
				names[name.GetString()] = value;

			if ( inFaultedWarps && faulted is null && element.TryGetProperty( "Shader GPU PC Address", out var pc )
				&& pc.ValueKind == JsonValueKind.String )
				faulted = pc.GetString().Split( ' ', 2 )[0];

			foreach ( var property in element.EnumerateObject() )
				Visit( property.Value, inFaultedWarps || property.NameEquals( "Faulted Warps" ) );
		}
	}

	static string SafeName( string name )
	{
		if ( string.IsNullOrEmpty( name ) ) return "unknown";
		var safe = new StringBuilder( name.Length );
		foreach ( var c in name ) safe.Append( c is '\\' or '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|' ? '_' : c );
		return safe.ToString();
	}

	/// <summary>Write a file under the dump folder's <c>aftermath_dumps</c>: its path, or null. <paramref name="numbered"/> fills <c>{0}</c> with the first free number.</summary>
	string Write( string name, ReadOnlySpan<byte> data, bool numbered = false )
	{
		if ( dumpFolder is null ) return null;
		try
		{
			var directory = System.IO.Path.Combine( dumpFolder, "aftermath_dumps" );
			System.IO.Directory.CreateDirectory( directory );
			for ( int i = 0; i < 1000; i++ )
			{
				var path = System.IO.Path.Combine( directory, numbered ? string.Format( name, i ) : name );
				if ( numbered && System.IO.File.Exists( path ) ) continue;
				System.IO.File.WriteAllBytes( path, data.ToArray() );
				lock ( written ) written.Add( path );
				return path;
			}
		}
		catch ( Exception e ) when ( e is System.IO.IOException or UnauthorizedAccessException )
		{
		}

		return null;
	}
}
