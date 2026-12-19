using Sandbox.Rendering;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sandbox;

/// <summary>
/// RenderAttributes are a set of values that are passed to the renderer.
/// They can be a variety of primitive types, textures, samplers or buffers.
/// You can access attributes in the shader by binding them to a variable:
/// <code>
/// float4 CornerRadius &lt; Attribute( "BorderRadius" ); &gt;;
/// Texture2D g_tColor 	&lt; Attribute( "Texture" ); SrgbRead( false ); &gt;;
/// </code>
/// </summary>
[Expose]
public partial class RenderAttributes
{
	private IRenderAttributeBacking attributes;
	private bool manuallyAllocated;

	internal static RenderAttributePool Pool = new();

	internal IRenderAttributeBacking Backing => attributes;

	internal void SetBacking( IRenderAttributeBacking a )
	{
		TryFree();
		attributes = a;
		manuallyAllocated = false;
	}

	public RenderAttributes()
	{
		attributes = RenderAttributeServices.Create();
		if ( attributes is null )
		{
			Managed = new ManagedRenderAttributes();
			return;
		}

		manuallyAllocated = true;

		// Borealis.Vulkan lowers attributes itself: it draws and dispatches with a managed copy of what's set
		KeepManagedCopy();
	}

	internal RenderAttributes( IRenderAttributeBacking attr )
	{
		SetBacking( attr );
	}

	/// <summary>
	/// Remove a value: from the managed set (or the managed copy of a native one), and from the native set with
	/// <paramref name="deleteNative"/> if there is one.
	/// </summary>
	internal void DeleteValue( StringToken name, Action<IRenderAttributeBacking, StringToken> deleteNative )
	{
		ManagedValues?.SetObject( name, null );
		if ( attributes?.IsValid == true ) deleteNative( attributes, name );
	}

	/// <summary>Remove a combo from the managed set.</summary>
	internal void DeleteCombo( StringToken name ) => ManagedValues?.RemoveCombo( name );

	/// <summary>
	/// Whether a get reads <paramref name="values"/> rather than the native set: a managed set's own values, or, on the render
	/// thread, the managed copy of a native set made here (every set here goes into the copy too, which Borealis.Vulkan draws
	/// with), as its frame was handed over. The native set is the main thread's and is written for the next frame meanwhile,
	/// so reading it on the render thread reads a value that belongs to a different frame.
	/// </summary>
	bool ReadsManaged( out ManagedRenderAttributes values )
	{
		if ( attributes?.IsValid != true )
		{
			values = Managed;
			return true;
		}

		values = manuallyAllocated && ThreadSafe.IsRenderThread ? Shadow : null;
		return values is not null;
	}

	~RenderAttributes()
	{
		TryFree();
	}

	private void TryFree()
	{
		if ( manuallyAllocated )
		{
			//
			// garry: I'm deleting these on the main thread. I don't think there's actually
			// any danger here because generally when you're using these you're passing them
			// into something (like a render) and it's using it immediately and not holding on
			// to it.
			//
			var a = attributes;
			ResourceServices.QueueDispose( a );
		}

		attributes = default;

		ClearUsedTextures();
	}

	public void Clear()
	{
		Managed?.Clear();
		Shadow?.Clear();
		if ( attributes?.IsValid != true ) return;

		lock ( usedTexturesLock )
		{
			attributes.Clear( true, true );
			ClearUsedTextures();
		}
	}

	internal void Clear( bool freeMemory )
	{
		Managed?.Clear();
		Shadow?.Clear();
		if ( attributes?.IsValid != true ) return;

		lock ( usedTexturesLock )
		{
			attributes.Clear( freeMemory, true );
			ClearUsedTextures();
		}
	}

	public void SetCombo( in StringToken k, in int value )
	{
		(Managed ?? Shadow)?.SetCombo( k, value );
		if ( attributes?.IsValid != true ) return;
		attributes.SetComboValue( k, (byte)value );
	}

	[Obsolete( "Please use SetComboEnum" )]
	public void SetCombo( in string k, in Enum value )
	{
		(Managed ?? Shadow)?.SetCombo( k, (byte)(int)(object)value );
		if ( attributes?.IsValid != true ) return;
		attributes.SetComboValue( k, (byte)(int)(object)value );
	}

	public void SetComboEnum<T>( in StringToken k, in T value ) where T : unmanaged, Enum
	{
		(Managed ?? Shadow)?.SetCombo( k, (byte)value.AsInt() );
		if ( attributes?.IsValid != true ) return;
		attributes.SetComboValue( k, (byte)value.AsInt() );
	}

	public void SetCombo( in StringToken k, in bool value )
	{
		SetCombo( k, value ? 1 : 0 );
	}

	public T GetComboEnum<T>( in StringToken k, in T defaultValue ) where T : Enum
	{
		if ( attributes?.IsValid != true )
			return Managed?.GetCombo( k ) is int managed ? (T)(object)managed : defaultValue;

		return (T)(object)(int)attributes.GetComboValue( k, (byte)(int)(object)defaultValue );
	}

	public bool GetComboBool( in StringToken k, in bool defaultValue = false )
	{
		if ( attributes?.IsValid != true )
			return Managed?.GetCombo( k ) is int managed ? managed == 1 : defaultValue;

		return attributes.GetComboValue( k, (byte)(defaultValue ? 1 : 0) ) == 1;
	}

	public int GetComboInt( in StringToken k, in int defaultValue = 0 )
	{
		if ( attributes?.IsValid != true )
			return Managed?.GetCombo( k ) ?? defaultValue;

		return attributes.GetComboValue( k, (byte)defaultValue );
	}

	/// <summary>
	/// Internal for a reason - don't expose!
	/// </summary>
	internal void SetPointer( in StringToken k, in IntPtr value )
	{
		if ( attributes?.IsValid != true ) return;
		attributes.SetPtrValue( k, value );
	}

	public void Set( in StringToken k, in int value )
	{
		(Managed ?? Shadow)?.SetInteger( k, value );
		if ( attributes?.IsValid != true ) return;
		attributes.SetIntValue( k, value );
	}

	public void Set( in StringToken k, in uint value )
	{
		(Managed ?? Shadow)?.SetInteger( k, value );
		if ( attributes?.IsValid != true ) return;
		attributes.SetIntValue( k, unchecked((int)value) );
	}

	public void Set( in StringToken k, in Vector2Int value )
	{
		(Managed ?? Shadow)?.Set( k, value.x, value.y );
		if ( attributes?.IsValid != true ) return;
		attributes.SetIntVector4DValue( k, value.x, value.y, 0, 0 );
	}

	public void Set( in StringToken k, in Vector3Int value )
	{
		(Managed ?? Shadow)?.Set( k, value.x, value.y, value.z );
		if ( attributes?.IsValid != true ) return;
		attributes.SetIntVector4DValue( k, value.x, value.y, value.z, 0 );
	}

	public void Set( in StringToken k, in Texture value, in int mip = -1 )
	{
		(Managed ?? Shadow)?.SetTexture( k, value, mip );
		if ( attributes?.IsValid != true ) return;

		// The texture is kept here, and whatever the native set held for the name (a material's file's) is cleared
		lock ( usedTexturesLock )
		{
			attributes.ClearTextureValue( k );
			SetUsedTexture( k, value );
		}
	}

	internal static int ClampMip( Texture texture, int mip )
	{
		if ( texture is null || mip == -1 )
			return mip;

		return Math.Clamp( mip, 0, Math.Max( texture.Mips - 1, 0 ) );
	}

	public void Set( in StringToken k, in SamplerState value )
	{
		(Managed ?? Shadow)?.SetObject( k, value );
		if ( attributes?.IsValid != true ) return;

		attributes.SetSamplerValue( k, value );
	}

	public void Set( in StringToken k, in float value )
	{
		(Managed ?? Shadow)?.Set( k, value );
		if ( attributes?.IsValid != true ) return;
		attributes.SetFloatValue( k, value );
	}
	public void Set( in StringToken k, in double value )
	{
		(Managed ?? Shadow)?.Set( k, (float)value );
		if ( attributes?.IsValid != true ) return;
		attributes.SetFloatValue( k, (float)value );
	}

	public void Set( in StringToken k, in string value )
	{
		(Managed ?? Shadow)?.SetObject( k, value );
		if ( attributes?.IsValid != true ) return;
		attributes.SetStringValue( k, value );
	}

	public void Set( in StringToken k, in bool value )
	{
		(Managed ?? Shadow)?.Set( k, value ? 1f : 0f );
		if ( attributes?.IsValid != true ) return;
		attributes.SetBoolValue( k, value );
	}

	public void Set( in StringToken k, in Vector4 value )
	{
		(Managed ?? Shadow)?.Set( k, value.x, value.y, value.z, value.w );
		if ( attributes?.IsValid != true ) return;
		attributes.SetVector4DValue( k, value );
	}

	public void Set( in StringToken k, in Angles value )
	{
		Set( k, new Vector3( value.pitch, value.yaw, value.roll ) );
	}

	public void Set( in StringToken k, in Vector3 value )
	{
		(Managed ?? Shadow)?.Set( k, value.x, value.y, value.z );
		if ( attributes?.IsValid != true ) return;
		attributes.SetVectorValue( k, value );
	}

	public void Set( in StringToken k, in Vector2 value )
	{
		(Managed ?? Shadow)?.Set( k, value.x, value.y );
		if ( attributes?.IsValid != true ) return;
		attributes.SetVector2DValue( k, value );
	}

	// Source 2's empty device makes no buffers, so only the managed values hold one
	public void Set( in StringToken k, in GpuBuffer value ) => (Managed ?? Shadow)?.SetObject( k, value );

	// The largest constant buffer native attributes take: Source 2's largest pooled bucket was 512 float4s, and the limit stays
	internal const int MaxConstantBufferSize = 8 * 1024;

	static void ThrowIfConstantBufferTooLarge( long size )
	{
		if ( size > MaxConstantBufferSize )
			throw new ArgumentOutOfRangeException( "value", $"Constant buffer data is {size} bytes, the maximum is {MaxConstantBufferSize}" );
	}

	/// <summary>
	/// Set a constant buffer to a specific value
	/// </summary>
	public unsafe void SetData<T>( in StringToken k, Span<T> value ) where T : unmanaged
	{
		if ( !SandboxedUnsafe.IsAcceptablePod<T>() )
			throw new ArgumentException( $"{nameof( T )} must be a POD type" );

		long actualSize = (long)value.Length * Unsafe.SizeOf<T>();
		if ( actualSize <= 0 ) return;
		if ( Managed is not null )
		{
			Managed.SetBytes( k, MemoryMarshal.AsBytes( value ) );
			return;
		}
		ThrowIfConstantBufferTooLarge( actualSize );
		Shadow?.SetBytes( k, MemoryMarshal.AsBytes( value ) );
	}

	/// <summary>
	/// Set a constant buffer to a specific value
	/// </summary>
	public unsafe void SetData<T>( in StringToken k, T value ) where T : unmanaged
	{
		if ( !SandboxedUnsafe.IsAcceptablePod<T>() )
			throw new ArgumentException( $"{nameof( T )} must be a POD type" );

		// Development builds check the struct's fields against the shader's members where it's bound (BindingChecks)
		(Managed ?? Shadow)?.SetBytes( k, MemoryMarshal.AsBytes( new ReadOnlySpan<T>( in value ) ), typeof( T ) );
		if ( attributes?.IsValid != true ) return;
		int actualSize = Unsafe.SizeOf<T>();
		if ( actualSize <= 0 ) return;
		ThrowIfConstantBufferTooLarge( actualSize );
	}


	/// <summary>
	/// Set a constant buffer to a specific value
	/// </summary>
	public unsafe void SetData<T>( in StringToken k, T[] value ) where T : unmanaged
	{
		if ( attributes?.IsValid != true && Managed is null ) return;
		SetData( k, value.AsSpan() );
	}

	/// <summary>
	/// Set a constant buffer to a specific value
	/// </summary>
	public unsafe void SetData<T>( in StringToken k, List<T> value ) where T : unmanaged
	{
		if ( attributes?.IsValid != true && Managed is null ) return;
		SetData( k, System.Runtime.InteropServices.CollectionsMarshal.AsSpan( value ) );
	}

	/// <summary>
	/// Get a bool value - else defaultValue if missing
	/// </summary>
	public bool GetBool( in StringToken name, in bool defaultValue = default )
	{
		if ( ReadsManaged( out var values ) ) return values?.GetFloats( name ) is { Length: > 0 } f ? f[0] != 0 : defaultValue;
		return attributes.GetBoolValue( name, defaultValue );
	}

	/// <summary>
	/// Get a vector3 value - else defaultValue if missing
	/// </summary>
	public Vector3 GetVector( in StringToken name, in Vector3 defaultValue = default )
	{
		if ( attributes?.IsValid != true ) return Managed?.GetFloats( name ) is { Length: >= 3 } f ? new Vector3( f[0], f[1], f[2] ) : defaultValue;
		return attributes.GetVectorValue( name, defaultValue );
	}

	/// <summary>
	/// Get a vector4 value - else defaultValue if missing
	/// </summary>
	public Vector4 GetVector4( in StringToken name, in Vector4 defaultValue = default )
	{
		if ( attributes?.IsValid != true )
		{
			return Managed?.GetFloats( name ) switch
			{
				{ Length: 2 } f => new Vector4( f[0], f[1], 0, 0 ),
				{ Length: 3 } f => new Vector4( f[0], f[1], f[2], 0 ),
				{ Length: >= 4 } f => new Vector4( f[0], f[1], f[2], f[3] ),
				_ => defaultValue
			};
		}
		return attributes.GetVector4DValue( name, defaultValue );
	}

	/// <summary>
	/// Get a vector4 value - else defaultValue if missing
	/// </summary>
	public Angles GetAngles( in StringToken name, in Angles defaultValue = default )
	{
		if ( attributes?.IsValid != true ) return Managed?.GetFloats( name ) is { Length: >= 3 } f ? new Angles( f[0], f[1], f[2] ) : defaultValue;

		var d = new Vector3( defaultValue.pitch, defaultValue.yaw, defaultValue.roll );
		d = attributes.GetVectorValue( name, d );

		return new Angles( d.x, d.y, d.z );
	}

	/// <summary>
	/// Get a float value - else defaultValue if missing
	/// </summary>
	public float GetFloat( in StringToken name, in float defaultValue = default )
	{
		if ( attributes?.IsValid != true ) return Managed?.GetFloats( name ) is { Length: > 0 } f ? f[0] : defaultValue;
		return attributes.GetFloatValue( name, defaultValue );
	}

	/// <summary>
	/// Get a int value - else defaultValue if missing
	/// </summary>
	public int GetInt( in StringToken name, in int defaultValue = default )
	{
		if ( attributes?.IsValid != true ) return Managed?.GetInt( name, defaultValue ) ?? defaultValue;
		return attributes.GetIntValue( name, defaultValue );
	}

	/// <summary>
	/// Get a uint value - else defaultValue if missing
	/// </summary>
	public uint GetUInt( in StringToken name, in uint defaultValue = default )
	{
		if ( attributes?.IsValid != true ) return Managed?.GetUInt( name, defaultValue ) ?? defaultValue;
		return unchecked((uint)attributes.GetIntValue( name, unchecked((int)defaultValue) ));
	}

	/// <summary>
	/// Get a matrix value - else defaultValue if missing
	/// </summary>
	public Matrix GetMatrix( in StringToken name, in Matrix defaultValue = default )
	{
		if ( attributes?.IsValid != true ) return Managed?.GetFloats( name ) is { Length: 16 } f ? MemoryMarshal.Cast<float, Matrix>( f )[0] : defaultValue;
		return attributes.GetVMatrixValue( name, defaultValue );
	}

	/// <summary>
	/// Get a texture value - else defaultValue if missing
	/// </summary>
	public Texture GetTexture( in StringToken name, in Texture defaultValue = default )
	{
		if ( attributes?.IsValid != true ) return Managed?.Get( name ) is ManagedRenderAttributes.TextureValue t ? t.Texture : defaultValue;
		if ( GetUsedTexture( name ) is { } set ) return set;

		return attributes.GetTexture( name ) ?? defaultValue;
	}

	public void Set( in StringToken k, in Matrix value )
	{
		(Managed ?? Shadow)?.Set( k, value );
		if ( attributes?.IsValid != true ) return;
		attributes.SetVMatrixValue( k, value );
	}

	internal void MergeTo( RenderAttributes renderAttributes )
	{
		if ( renderAttributes is null ) throw new ArgumentNullException( nameof( renderAttributes ) );
		if ( (Managed ?? Shadow) is { } source && renderAttributes.Managed is not null )
		{
			source.MergeTo( renderAttributes.Managed );
			return;
		}

		// A native set that keeps a managed copy takes the values into the copy too, so a backend reading the copy sees what
		// was merged (the scene's render attributes merged into a camera's, which Borealis.Vulkan draws its view with)
		if ( (Managed ?? Shadow) is { } values && renderAttributes.Shadow is { } copy ) values.MergeTo( copy );

		if ( attributes?.IsValid != true || renderAttributes.attributes?.IsValid != true ) return;

		lock ( renderAttributes.usedTexturesLock )
		{
			attributes.MergeToPtr( renderAttributes.attributes );
			MergeUsedTexturesTo( renderAttributes );
		}
	}

	// These are for backwards compatibility with compiled shit
	public void SetCombo( [StringToken.Convert] in string k, in int value ) => SetCombo( (StringToken)k, value );
	public void SetCombo( [StringToken.Convert] in string k, in bool value ) => SetCombo( (StringToken)k, value );
	public void Set( [StringToken.Convert] in string k, in bool value ) => Set( (StringToken)k, value );
	public void Set( [StringToken.Convert] in string k, in int value ) => Set( (StringToken)k, value );
	public void Set( [StringToken.Convert] in string k, in uint value ) => Set( (StringToken)k, value );
	public void Set( [StringToken.Convert] in string k, in Vector2Int value ) => Set( (StringToken)k, value );
	public void Set( [StringToken.Convert] in string k, in Vector3Int value ) => Set( (StringToken)k, value );
	public void Set( [StringToken.Convert] in string k, in Vector4 value ) => Set( (StringToken)k, value );
	public void Set( [StringToken.Convert] in string k, in Vector3 value ) => Set( (StringToken)k, value );
	public void Set( [StringToken.Convert] in string k, in Vector2 value ) => Set( (StringToken)k, value );
	public void Set( [StringToken.Convert] in string k, in Matrix value ) => Set( (StringToken)k, value );
	public void Set( [StringToken.Convert] in string k, in Angles value ) => Set( (StringToken)k, value );
	public void Set( [StringToken.Convert] in string k, in string value ) => Set( (StringToken)k, value );
	public void Set( [StringToken.Convert] in string k, in Texture value, in int mip = -1 ) => Set( (StringToken)k, value, mip );
	public void Set( [StringToken.Convert] in string k, in float value ) => Set( (StringToken)k, value );
	public void Set( [StringToken.Convert] in string k, in double value ) => Set( (StringToken)k, (float)value );
	public Texture GetTexture( [StringToken.Convert] in string name, in Texture defaultValue = default ) => GetTexture( (StringToken)name, defaultValue );

}
