using System.Runtime.InteropServices;
using System.Text;

namespace Borealis.Slang.Native;

/// <summary>An <c>ISlangWriter</c> that keeps what Slang writes to it, as text.</summary>
internal sealed unsafe class SlangWriter : IDisposable
{
	// ISlangUnknown, ISlangWriter
	static readonly Guid Unknown = new( 0x00000000, 0x0000, 0x0000, 0xC0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46 );
	static readonly Guid Writer = new( 0xec457f0e, 0x9add, 0x4e6b, 0x85, 0x1c, 0xd7, 0xfa, 0x71, 0x6d, 0x15, 0xfd );

	static readonly IntPtr* vtable = CreateVtable();

	struct Object
	{
		public IntPtr* Vtable;
		public IntPtr Handle;
	}

	readonly List<byte> written = [];
	readonly Object* instance;
	void* append;
	bool failed;
	GCHandle self;

	/// <summary>The COM object to hand Slang. Valid until disposed; Slang's references don't keep it alive.</summary>
	public IntPtr Pointer => (IntPtr)instance;

	/// <summary>What was written so far; null when some of it couldn't be kept.</summary>
	public string Text => failed ? null : Encoding.UTF8.GetString( CollectionsMarshal.AsSpan( written ) );

	public SlangWriter()
	{
		self = GCHandle.Alloc( this );
		instance = (Object*)NativeMemory.Alloc( (nuint)sizeof( Object ) );
		instance->Vtable = vtable;
		instance->Handle = GCHandle.ToIntPtr( self );
	}

	static IntPtr* CreateVtable()
	{
		var table = (IntPtr*)NativeMemory.Alloc( (nuint)(9 * sizeof( IntPtr )) );
		table[0] = (IntPtr)(delegate* unmanaged< IntPtr, Guid*, IntPtr*, int >)&QueryInterface;
		table[1] = (IntPtr)(delegate* unmanaged< IntPtr, uint >)&AddRef;
		table[2] = (IntPtr)(delegate* unmanaged< IntPtr, uint >)&Release;
		table[3] = (IntPtr)(delegate* unmanaged< IntPtr, nuint, byte* >)&BeginAppendBuffer;
		table[4] = (IntPtr)(delegate* unmanaged< IntPtr, byte*, nuint, int >)&Write;
		table[5] = (IntPtr)(delegate* unmanaged< IntPtr, byte*, nuint, int >)&Write;
		table[6] = (IntPtr)(delegate* unmanaged< IntPtr, void >)&Flush;
		table[7] = (IntPtr)(delegate* unmanaged< IntPtr, byte >)&IsConsole;
		table[8] = (IntPtr)(delegate* unmanaged< IntPtr, int, int >)&SetMode;
		return table;
	}

	static SlangWriter Of( IntPtr self ) => (SlangWriter)GCHandle.FromIntPtr( ((Object*)self)->Handle ).Target;

	[UnmanagedCallersOnly]
	static int QueryInterface( IntPtr self, Guid* guid, IntPtr* result )
	{
		if ( *guid == Unknown || *guid == Writer )
		{
			*result = self;
			return 0;
		}

		*result = IntPtr.Zero;
		return unchecked((int)0x80004002); // E_NOINTERFACE
	}

	// The object's lifetime is the request's (Dispose), not Slang's
	[UnmanagedCallersOnly]
	static uint AddRef( IntPtr self ) => 1;

	[UnmanagedCallersOnly]
	static uint Release( IntPtr self ) => 1;

	[UnmanagedCallersOnly]
	static byte* BeginAppendBuffer( IntPtr self, nuint size )
	{
		var writer = Of( self );
		try
		{
			return (byte*)(writer.append = NativeMemory.Realloc( writer.append, size ));
		}
		catch ( OutOfMemoryException )
		{
			writer.failed = true;
			return null;
		}
	}

	// Ending an append buffer is a write of it
	[UnmanagedCallersOnly]
	static int Write( IntPtr self, byte* text, nuint length )
	{
		var writer = Of( self );
		try
		{
			writer.written.AddRange( new ReadOnlySpan<byte>( text, checked((int)length) ) );
			return 0;
		}
		catch ( Exception )
		{
			// Slang doesn't look at the result
			writer.failed = true;
			return unchecked((int)0x80004005); // E_FAIL
		}
	}

	[UnmanagedCallersOnly]
	static void Flush( IntPtr self ) { }

	[UnmanagedCallersOnly]
	static byte IsConsole( IntPtr self ) => 0;

	[UnmanagedCallersOnly]
	static int SetMode( IntPtr self, int mode ) => 0;

	public void Dispose()
	{
		if ( !self.IsAllocated ) return;
		NativeMemory.Free( append );
		NativeMemory.Free( instance );
		self.Free();
	}
}
