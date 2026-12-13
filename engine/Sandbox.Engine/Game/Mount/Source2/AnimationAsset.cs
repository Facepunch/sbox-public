using Sandbox.Animation;

namespace Sandbox.Mounting;

public abstract partial class Source2Mount
{
	sealed class AnimationAsset( Content content, string file ) : ResourceLoader<Source2Mount>
	{
		protected override object Load()
		{
			if ( content.Read( file ) is not { } bytes ) return null;

			return Type == ResourceType.AnimationSkeleton ? ReadSkeleton( Path, bytes, ResolveSkeleton )
				: ReadClip( Path, bytes, ResolveSkeleton, ResolveClip );
		}

		Clip ResolveClip( string source ) =>
			Host.FindDependency( System.IO.Path.ChangeExtension( source, ".anim" ), ResourceType.AnimationClip ) is { } uri ? Clip.Load( uri ) : null;

		Skeleton ResolveSkeleton( string source ) =>
			Host.FindDependency( System.IO.Path.ChangeExtension( source, ".skel" ), ResourceType.AnimationSkeleton ) is { } uri ? Skeleton.Load( uri ) : null;
	}

	/// <summary>Load a compiled clip and bind its compressed tracks to the authored skeleton.</summary>
	internal static Clip ReadClip( string name, byte[] bytes, Func<string, Skeleton> resolveSkeleton, Func<string, Clip> resolveClip = null )
	{
		ThreadSafe.AssertIsMainThread();
		return CompiledAnimation.Read( bytes, data => Create( name, data ) );

		Clip Create( string path, KeyValues3 data )
		{
			var skeleton = resolveSkeleton( CompiledAnimation.ReferencePath( data.FindMember( "m_skeleton" ) ) );
			if ( skeleton is not { IsError: false } ) return null;

			var refs = data.FindMember( "m_secondaryAnimations" );
			var count = refs.IsNull ? 0 : refs.GetArrayLength();
			var builder = Clip.Builder;
			builder.Skeleton = skeleton;
			for ( int i = 0; i < count; i++ )
			{
				var item = refs.GetArrayElement( i );
				var clip = item.IsTable() && !item.FindMember( "m_nNumFrames" ).IsNull ? Create( $"{path}/secondary_{i}.anim", item ) : resolveClip?.Invoke( CompiledAnimation.ReferencePath( item ) );
				if ( clip is not { IsError: false } ) return null;
				builder.AddSecondaryAnimation( clip );
			}

			ClipEvent.Import( data.FindMember( "m_events" ) );
			return builder.Create( path, data );
		}
	}

	/// <summary>Load a compiled animation skeleton from its resource bytes.</summary>
	internal static Skeleton ReadSkeleton( string name, byte[] bytes, Func<string, Skeleton> resolveSkeleton = null )
	{
		ThreadSafe.AssertIsMainThread();
		return CompiledAnimation.Read( bytes, data =>
		{
			var refs = data.FindMember( "m_secondarySkeletons" );
			var count = refs.IsNull ? 0 : refs.GetArrayLength();
			var builder = new SkeletonBuilder( data );
			for ( int i = 0; i < count; i++ )
			{
				var item = refs.GetArrayElement( i );
				var rig = resolveSkeleton?.Invoke( CompiledAnimation.ReferencePath( item.FindMember( "m_skeleton" ) ) );
				if ( rig is not { IsError: false } ) return null;
				item.SetMemberString( "m_skeleton", rig.ResourcePath.Replace( ':', '_' ) );
				builder.AddSecondarySkeleton( rig, item.GetMemberString( "m_attachToBoneID" ) );
			}

			return builder.Create( name );
		} );
	}
}
