using System.Linq;
using System.Reflection;
using Sandbox.MovieMaker;
using Sandbox.MovieMaker.Compiled;

namespace Sandbox.MovieMaker;

#nullable enable

/// <summary>
/// Converts compiled blocks and resolves targets for editable movie projects.
/// </summary>
[Expose]
public static class MovieAuthoringExtensions
{
	/// <summary>
	/// Gets the <see cref="GameObject"/> that the given property is contained within.
	/// </summary>
	public static GameObject? GetTargetGameObject( this ITrackTarget property )
	{
		while ( property is ITrackProperty memberProperty )
		{
			property = memberProperty.Parent;
		}

		return property switch
		{
			ITrackReference<GameObject> goProperty => goProperty.Value,
			ITrackReference { Value: Component cmp } => cmp.GameObject,
			_ => null
		};
	}

	/// <summary>
	/// Repeats a time range with <paramref name="innerDuration"/> to fill up the given <paramref name="outerRange"/>.
	/// </summary>
	public static IEnumerable<(MovieTimeRange Range, MovieTransform Transform)> Repeat( this MovieTime innerDuration,
		MovieTimeRange outerRange )
	{
		return new MovieTimeRange( 0d, innerDuration ).Repeat( outerRange );
	}

	/// <summary>
	/// Repeats a <paramref name="innerRange"/> to fill up the given <paramref name="outerRange"/>.
	/// </summary>
	public static IEnumerable<(MovieTimeRange Range, MovieTransform Transform)> Repeat( this MovieTimeRange innerRange, MovieTimeRange outerRange )
	{
		if ( !innerRange.Duration.IsPositive )
		{
			// Avoid infinite loops

			yield break;
		}

		var duration = innerRange.Duration;
		var firstIndex = (outerRange.Start - innerRange.Start).GetFrameIndex( duration );
		var lastIndex = (outerRange.End - innerRange.Start).GetFrameIndex( duration );

		// A long index, so the loop still ends when the last index is int.MaxValue.
		for ( long index = firstIndex; index <= lastIndex; index++ )
		{
			var offset = duration * (int)index;

			// Clamp before offsetting, so the last repeat can end exactly at the end of the time range.
			yield return (innerRange.Clamp( outerRange - offset ) + offset, new MovieTransform( offset ));
		}
	}

	/// <summary>
	/// Given two ascending lists of time ranges, union any overlapping pairs between the two lists and return them.
	/// </summary>
	public static IEnumerable<MovieTimeRange> Union( this IEnumerable<MovieTimeRange> first, IEnumerable<MovieTimeRange> second )
	{
		using var enumeratorA = first.GetEnumerator();
		using var enumeratorB = second.GetEnumerator();

		var hasItemA = enumeratorA.MoveNext();
		var hasItemB = enumeratorB.MoveNext();

		while ( hasItemA || hasItemB )
		{
			var next = !hasItemB || hasItemA && enumeratorA.Current.Start <= enumeratorB.Current.Start
				? enumeratorA.Current
				: enumeratorB.Current;

			while ( true )
			{
				if ( hasItemA && next.Intersect( enumeratorA.Current ) is not null )
				{
					next = next.Union( enumeratorA.Current );
					hasItemA = enumeratorA.MoveNext();
					continue;
				}

				if ( hasItemB && next.Intersect( enumeratorB.Current ) is not null )
				{
					next = next.Union( enumeratorB.Current );
					hasItemB = enumeratorB.MoveNext();
					continue;
				}

				break;
			}

			yield return next;
		}
	}

	private static MethodInfo ToProjectBlockMethod { get; } = typeof( MovieAuthoringExtensions )
		.GetMethods( BindingFlags.Static | BindingFlags.Public )
		.First( x => x is { IsGenericMethodDefinition: true, Name: nameof( ToProjectBlock ) } );

	public static IEnumerable<IProjectPropertyBlock> ToProjectBlocks( this IEnumerable<ICompiledPropertyBlock> blocks ) =>
		blocks.Select( x => x.ToProjectBlock() );

	public static IEnumerable<PropertyBlock<T>> ToProjectBlocks<T>( this IEnumerable<ICompiledPropertyBlock<T>> blocks ) =>
		blocks.Select( x => x.ToProjectBlock() );

	public static IProjectPropertyBlock ToProjectBlock( this ICompiledPropertyBlock block )
	{
		return (IProjectPropertyBlock)ToProjectBlockMethod.MakeGenericMethod( block.PropertyType )
			.Invoke( null, [block] )!;
	}

	public static PropertyBlock<T> ToProjectBlock<T>( this ICompiledPropertyBlock<T> block )
	{
		return block switch
		{
			CompiledConstantBlock<T> constantBlock => constantBlock,
			CompiledSampleBlock<T> sampleBlock => sampleBlock,
			_ => throw new NotImplementedException()
		};
	}
}
