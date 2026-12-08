using Breen;

namespace Sandbox;

internal sealed partial class TypeLibraryScriptResolver : IBindingResolver
{
	private static readonly Binding memorySpan = TypedSpanBinding<Span<byte>>( ( Memory<byte> memory ) => memory.Span );
	private static readonly Binding readOnlyMemorySpan = TypedSpanBinding<ReadOnlySpan<byte>>( ( ReadOnlyMemory<byte> memory ) => memory.Span );

	private static Binding TypedSpanBinding<TSpan>( Delegate operation ) where TSpan : allows ref struct
		=> new Binding( typeof( TSpan ), static ( in Value receiver, ReadOnlySpan<Value> arguments )
			=> throw new InvalidOperationException( "Borrowed spans require typed execution." ) ).With( typedInvoke: operation );

	private static readonly SliceBindings<Span<byte>> mutableSlices = new(
		static ( span, start ) => span.Slice( start ),
		static ( span, start, length ) => span.Slice( start, length ) );

	private static readonly SliceBindings<ReadOnlySpan<byte>> readOnlySlices = new(
		static ( span, start ) => span.Slice( start ),
		static ( span, start, length ) => span.Slice( start, length ) );

	/// <summary>
	/// Byte memory views and slices borrow their backing storage. These calls stay typed for the
	/// invocation even though the general reflection binder rejects ref-struct results on struct receivers.
	/// </summary>
	Binding IBindingResolver.ResolveOperation( in OperationRequest request )
	{
		if ( request.Operation == Operation.GetMember && !request.IsStatic && request.Name == nameof( Memory<byte>.Span )
			&& request.ArgumentTypes.IsEmpty && request.GenericTypeArguments.IsEmpty )
		{
			if ( request.TargetType == typeof( Memory<byte> ) )
			{
				return memorySpan;
			}

			if ( request.TargetType == typeof( ReadOnlyMemory<byte> ) )
			{
				return readOnlyMemorySpan;
			}
		}

		if ( request.Operation != Operation.Call || request.IsStatic || request.Name != nameof( Span<byte>.Slice )
			|| !request.GenericTypeArguments.IsEmpty )
		{
			return null;
		}

		if ( request.TargetType == typeof( Span<byte> ) )
		{
			return mutableSlices.Resolve( request.ArgumentTypes, request.ArgumentNames );
		}

		return request.TargetType == typeof( ReadOnlySpan<byte> )
			? readOnlySlices.Resolve( request.ArgumentTypes, request.ArgumentNames ) : null;
	}

	private sealed class SliceBindings<TSpan> where TSpan : allows ref struct
	{
		private readonly Binding suffix;
		private readonly Binding range;
		private readonly Binding reversed;

		internal SliceBindings( Func<TSpan, int, TSpan> suffix, Func<TSpan, int, int, TSpan> range )
		{
			this.suffix = TypedSpanBinding<TSpan>( suffix );
			this.range = TypedSpanBinding<TSpan>( range );
			this.reversed = TypedSpanBinding<TSpan>( (Func<TSpan, int, int, TSpan>)(( span, length, start ) => range( span, start, length )) );
		}

		internal Binding Resolve( ReadOnlySpan<Type> arguments, ReadOnlySpan<string> names )
		{
			if ( arguments.Length is < 1 or > 2 || !IsIndex( arguments[0] ) )
			{
				return null;
			}

			if ( arguments.Length == 1 )
			{
				return names.IsEmpty || names[0] is null or "start" ? suffix : null;
			}

			if ( !IsIndex( arguments[1] ) )
			{
				return null;
			}

			if ( names.IsEmpty || (names[0] is null or "start" && names[1] is null or "length") )
			{
				return range;
			}

			return names[0] == "length" && names[1] == "start" ? reversed : null;
		}

		private static bool IsIndex( Type type ) => type == typeof( int ) || type == typeof( short ) || type == typeof( ushort )
			|| type == typeof( sbyte ) || type == typeof( byte ) || type == typeof( char );
	}
}
