using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Sandbox.Animation;

[Expose]
public sealed class ClipBuilder
{
	private readonly List<Transform> transforms = [];
	private readonly List<Transform> rootMotion = [];
	private readonly List<(float Time, string Name)> syncEvents = [];
	private readonly List<(string Set, string Channel, float[] Values)> floatTracks = [];
	private readonly List<Clip> secondaryAnimations = [];
	private int boneCount;

	/// <summary>Add a clip for a secondary rig. Playback matches the rig supplied by the graph.</summary>
	public ClipBuilder AddSecondaryAnimation( Clip clip )
	{
		if ( !Skeleton.IsValid() ) throw new InvalidOperationException( "Set the skeleton before adding secondary animations." );
		if ( !clip.IsValid() ) throw new ArgumentException( "A valid secondary clip is required.", nameof( clip ) );
		secondaryAnimations.Add( clip );
		return this;
	}

	public Skeleton Skeleton
	{
		get;
		set
		{
			if ( (FrameCount > 0 || secondaryAnimations.Count > 0) && !ReferenceEquals( field, value ) )
				throw new InvalidOperationException( "The skeleton cannot change after adding frames or secondary animations." );
			field = value;
		}
	}
	public float FrameRate { get; set; } = 30f;
	public bool IsAdditive { get; set; }
	public bool DisableInterpolation { get; set; }
	public int FrameCount => rootMotion.Count > 0 ? rootMotion.Count : floatTracks.Count > 0 ? floatTracks[0].Values.Length : 0;

	/// <summary>
	/// Add a bone frame with no root motion.
	/// </summary>
	public ClipBuilder AddFrame( Transform[] boneTransforms ) => AddFrame( boneTransforms.AsSpan() );

	public ClipBuilder AddFrame( ReadOnlySpan<Transform> boneTransforms ) => AddFrame( boneTransforms, Transform.Zero );

	/// <summary>
	/// Add a bone frame with root motion.
	/// </summary>
	public ClipBuilder AddFrame( Transform[] boneTransforms, Transform motion ) => AddFrame( boneTransforms.AsSpan(), motion );

	public ClipBuilder AddFrame( ReadOnlySpan<Transform> boneTransforms, Transform motion )
	{
		if ( !Skeleton.IsValid() )
			throw new InvalidOperationException( "Set a valid skeleton before adding clip frames." );
		if ( boneTransforms.Length != Skeleton.BoneCount )
			throw new ArgumentException( "Each frame must contain one parent-local transform per skeleton bone.", nameof( boneTransforms ) );
		if ( rootMotion.Count > 0 && boneCount != Skeleton.BoneCount )
			throw new InvalidOperationException( "The skeleton's bone count changed after adding frames." );

		foreach ( var transform in boneTransforms )
			SkeletonBuilder.ValidateTransform( transform );
		SkeletonBuilder.ValidateTransform( motion );

		boneCount = boneTransforms.Length;
		foreach ( var transform in boneTransforms )
			transforms.Add( transform.WithRotation( transform.Rotation.Normal ) );
		rootMotion.Add( motion.WithRotation( motion.Rotation.Normal ) );
		return this;
	}

	/// <summary>
	/// Add one sample per frame to a float channel.
	/// </summary>
	public ClipBuilder AddFloatChannelTrack( string set, string channel, float[] values ) => AddFloatChannelTrack( set, channel, values.AsSpan() );

	/// <summary>
	/// Add one sampled value per frame for a channel declared on the skeleton. Values are
	/// copied and may be outside 0 to 1. Clips without bone frames hold the reference pose.
	/// Additive clips take channel deltas and hold identity additive bone transforms.
	/// </summary>
	public ClipBuilder AddFloatChannelTrack( string set, string channel, ReadOnlySpan<float> values )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( set );
		ArgumentException.ThrowIfNullOrWhiteSpace( channel );
		if ( !Skeleton.IsValid() )
			throw new InvalidOperationException( "Set a valid skeleton before adding float channel tracks." );
		if ( !Skeleton.native.HasFloatChannel( set, channel ) )
			throw new ArgumentException( $"The skeleton has no float channel '{channel}' in set '{set}'.", nameof( channel ) );
		if ( values.IsEmpty )
			throw new ArgumentException( "A float channel track must contain at least one sample.", nameof( values ) );
		if ( floatTracks.Any( track => string.Equals( track.Set, set, StringComparison.OrdinalIgnoreCase )
			&& string.Equals( track.Channel, channel, StringComparison.OrdinalIgnoreCase ) ) )
			throw new ArgumentException( $"Float channel '{channel}' in set '{set}' already has a track.", nameof( channel ) );
		if ( floatTracks.Count > 0 && values.Length != floatTracks[0].Values.Length )
			throw new ArgumentException( "Float channel tracks must have the same number of samples.", nameof( values ) );

		var minimum = float.MaxValue;
		var maximum = float.MinValue;
		foreach ( var value in values )
		{
			if ( !float.IsFinite( value ) )
				throw new ArgumentException( "Float channel samples must be finite.", nameof( values ) );
			minimum = MathF.Min( minimum, value );
			maximum = MathF.Max( maximum, value );
		}
		if ( !float.IsFinite( maximum - minimum ) )
			throw new ArgumentException( "The float channel's sample range is too large to encode.", nameof( values ) );

		floatTracks.Add( (set, channel, values.ToArray()) );
		return this;
	}

	/// <summary>
	/// Add one sample per frame to a morph channel.
	/// </summary>
	public ClipBuilder AddMorphTrack( string name, float[] weights ) => AddMorphTrack( name, weights.AsSpan() );

	/// <summary>
	/// Add one morph weight per frame. The morph must be declared with SkeletonBuilder.AddMorphChannels.
	/// </summary>
	public ClipBuilder AddMorphTrack( string name, ReadOnlySpan<float> weights ) => AddFloatChannelTrack( "MorphChannel", name, weights );

	const int MaxEvents = 1024;
	const int MaxEventBytes = 1024 * 1024;
	readonly List<(float Time, float Duration, string Type, string Json)> managedEvents = new();
	int eventBytes;

	/// <summary>Add a registered game-defined animation event with normalized start time and duration.
	/// Each clip accepts 1024 events and 1 MiB of event data, with up to 64 KiB of JSON per event.</summary>
	public ClipBuilder AddEvent( float time, AnimationEvent payload, float duration = 0f )
	{
		ArgumentNullException.ThrowIfNull( payload );
		if ( !float.IsFinite( time ) || time < 0 || time > 1 )
			throw new ArgumentOutOfRangeException( nameof( time ) );
		if ( !float.IsFinite( duration ) || duration < 0 || duration > 1f - time )
			throw new ArgumentOutOfRangeException( nameof( duration ) );

		var type = payload.GetType();
		var name = type.FullName;
		if ( name is null || name.Length > AnimationEvent.MaxTypeNameLength || AnimationEvent.ResolveType( name )?.TargetType != type )
			throw new ArgumentException( "The event must have a registered, unambiguous animation event type.", nameof( payload ) );

		var buffer = new EventBuffer();
		using ( var writer = new Utf8JsonWriter( buffer, new JsonWriterOptions { MaxDepth = 64 } ) )
		{
			Json.Serialize( writer, payload, type );
		}

		// A converter or property getter may have added another event during serialization.
		lock ( managedEvents )
		{
			int size = Encoding.UTF8.GetByteCount( name ) + buffer.Length;
			if ( managedEvents.Count >= MaxEvents || size > MaxEventBytes - eventBytes )
				throw new InvalidOperationException( "Clip event limit exceeded." );
			managedEvents.Add( (time, duration, name, buffer.ToString()) );
			eventBytes += size;
		}
		return this;
	}

	// Writer reservations can be larger than the final UTF-8 payload.
	sealed class EventBuffer : IBufferWriter<byte>
	{
		readonly ArrayBufferWriter<byte> writer = new();
		public int Length => writer.WrittenCount;

		public Memory<byte> GetMemory( int sizeHint = 0 )
		{
			// UTF-16 transcoding reserves up to three bytes per character plus token overhead.
			if ( sizeHint > 3 * AnimationEvent.MaxJsonBytes + 4096 )
				throw new ArgumentException( "Animation event payload exceeds its byte budget." );
			return writer.GetMemory( sizeHint );
		}

		public Span<byte> GetSpan( int sizeHint = 0 ) => GetMemory( sizeHint ).Span;

		public void Advance( int count )
		{
			if ( count > AnimationEvent.MaxJsonBytes - Length )
				throw new ArgumentException( "Animation event payload exceeds its byte budget." );
			writer.Advance( count );
		}

		public override string ToString() => Encoding.UTF8.GetString( writer.WrittenSpan );
	}

	public ClipBuilder AddSyncEvent( float time, string name = "" )
	{
		if ( !float.IsFinite( time ) || time < 0f || time >= 1f )
			throw new ArgumentOutOfRangeException( nameof( time ), "Sync event time must be normalized between zero and one, excluding one." );
		if ( syncEvents.Count > 0 && time <= syncEvents[^1].Time )
			throw new ArgumentException( "Sync events must be added in increasing time order.", nameof( time ) );

		syncEvents.Add( (time, name ?? "") );
		return this;
	}

	public Clip Create( string name = null ) => Create( name, default );

	internal unsafe Clip Create( string name, KeyValues3 compiledData )
	{
		ThreadSafe.AssertIsMainThread();
		if ( !Skeleton.IsValid() || (FrameCount == 0 && compiledData.IsNull) || (rootMotion.Count > 0 && boneCount != Skeleton.BoneCount) )
			throw new InvalidOperationException( "A clip must have a valid skeleton and matching frames." );
		if ( floatTracks.Any( track => track.Values.Length != FrameCount ) )
			throw new InvalidOperationException( "Each float channel track must contain one sample per clip frame." );
		if ( !float.IsFinite( FrameRate ) || FrameRate <= 0f )
			throw new InvalidOperationException( "Clip frame rate must be finite and positive." );
		if ( !float.IsFinite( (FrameCount - 1) / FrameRate ) )
			throw new InvalidOperationException( "Clip duration must be finite." );

		name = string.IsNullOrWhiteSpace( name ) ? "runtime_clip.anim" : name.Trim();
		KeyValues3 references = default;
		if ( !compiledData.IsNull )
		{
			if ( FrameCount != 0 || managedEvents.Count != 0 || syncEvents.Count != 0 )
				throw new InvalidOperationException( "Compressed clips already supply their frames and events." );
			compiledData.SetMemberString( "m_skeleton", Skeleton.ResourcePath.Replace( ':', '_' ) );
			references = compiledData.FindMember( "m_secondaryAnimations" );
			if ( (references.IsNull ? 0 : references.GetArrayLength()) != secondaryAnimations.Count ) return null;
			// Embedded clips are tables. Rebuild the references instead of changing a table into a string.
			if ( secondaryAnimations.Count > 0 ) references.SetToEmptyArray();
		}

		var builder = NativeEngine.AnimationClipBuilder.Create( Skeleton.native );
		try
		{
			foreach ( var secondary in secondaryAnimations )
			{
				if ( !secondary.IsValid() )
				{
					if ( !compiledData.IsNull ) return null;
					throw new InvalidOperationException( "The secondary animation is no longer valid." );
				}
				var path = secondary.ResourcePath.Replace( ':', '_' );
				if ( !builder.AddSecondaryAnimation( path, secondary.native ) )
					throw new InvalidOperationException( "Each secondary animation must target a distinct rig other than the primary skeleton." );
				if ( !references.IsNull ) references.ArrayAddToTail().SetValueString( path );
			}

			Clip Publish()
			{
				var clip = Clip.FromNative( builder.CreateResource( name.Replace( ':', '_' ), Skeleton.ResourcePath, FrameRate, IsAdditive, DisableInterpolation, compiledData ), name, procedural: true );
				if ( !compiledData.IsNull ) return clip;
				return clip ?? throw new InvalidOperationException( $"Failed to create animation clip '{name}'." );
			}

			if ( !compiledData.IsNull ) return Publish();

			var boneOffset = Skeleton.BoneOffset;
			var hasFrames = rootMotion.Count > 0;
			var storedFrames = CollectionsMarshal.AsSpan( transforms );
			var uploadBuffer = !hasFrames || boneOffset > 0 ? new Transform[Skeleton.BoneCount + boneOffset] : null;
			if ( boneOffset > 0 )
				uploadBuffer[0] = IsAdditive ? Transform.Zero.WithScale( 0f ) : Transform.Zero;

			if ( !hasFrames )
			{
				foreach ( var bone in Skeleton.Bones )
					uploadBuffer[bone.Index + boneOffset] = IsAdditive ? Transform.Zero.WithScale( 0f ) : bone.LocalTransform;
			}
			for ( var i = 0; i < FrameCount; ++i )
			{
				var frame = uploadBuffer.AsSpan();
				if ( hasFrames )
				{
					var boneTransforms = storedFrames.Slice( i * boneCount, boneCount );
					if ( boneOffset == 0 ) frame = boneTransforms;
					else boneTransforms.CopyTo( frame[boneOffset..] );
				}
				fixed ( Transform* data = frame )
				{
					if ( !builder.AddFrame( (IntPtr)data, frame.Length, hasFrames ? rootMotion[i] : Transform.Zero ) )
						throw new InvalidOperationException( $"Failed to add frame {i} to animation clip '{name}'." );
				}
			}
			foreach ( var track in floatTracks )
			{
				fixed ( float* data = track.Values )
				{
					if ( !builder.AddFloatChannelTrack( track.Set, track.Channel, (IntPtr)data, track.Values.Length ) )
						throw new InvalidOperationException( $"Failed to add float channel '{track.Channel}' in set '{track.Set}' to animation clip '{name}'." );
				}
			}
			lock ( managedEvents )
			{
				foreach ( var e in managedEvents.OrderBy( x => x.Time ) )
					builder.AddManagedEvent( e.Time, e.Duration, e.Type, e.Json );
			}
			foreach ( var marker in syncEvents )
				builder.AddSyncEvent( marker.Time, marker.Name );

			return Publish();
		}
		finally
		{
			builder.DeleteThis();
		}
	}
}
