using Sandbox.Audio;

namespace Sandbox;

internal static partial class DebugOverlay
{
	public partial class Audio
	{
		const string Font = "Roboto Mono";
		const float Gap = 12;
		const float Indent = 14;
		const float MeterWidth = 80;
		const int MaxSounds = 24;
		const int MaxNameLength = 32;

		static readonly TextRendering.Outline _outline = new() { Color = Color.Black, Size = 2, Enabled = true };
		static readonly List<SoundHandle> _handles = new();
		static readonly List<(Mixer Mixer, int Depth)> _mixers = new();

		readonly record struct SoundColumns( float Index, float Name, float Mixer, float SubLabel );

		internal static void Draw( Painter painter, ref Vector2 pos )
		{
			var scene = Application.GetActiveScene();
			var drawPos = new Vector2( pos.x + 24, pos.y );
			var startY = drawPos.y;

			_handles.Clear();
			SoundHandle.GetActive( _handles );
			FilterToScene( _handles, scene );
			_handles.Sort( static ( a, b ) => a._createdIndex.CompareTo( b._createdIndex ) );

			var listener = GetPrimaryListener( scene );

			Header( painter, ref drawPos, "Audio" );

			Header( painter, ref drawPos, "Mixers" );
			MixerTable( painter, ref drawPos );
			drawPos.y += 6;

			Header( painter, ref drawPos, "Performance" );
			RowStr( painter, ref drawPos, "Sim update", $"{SoundSimulationSystem.LastSimUpdateMs:F2} ms" );
			RowStr( painter, ref drawPos, "Mix thread", $"{MixingThread.AverageMixTimeMs:F2} ms avg" );
			RowStr( painter, ref drawPos, "Occ avg wait", $"{SoundSimulationSystem.AvgOccWaitFrames:F1} frames" );
			RowStr( painter, ref drawPos, "Room avg wait", $"{SoundSimulationSystem.AvgRoomWaitFrames:F1} frames" );
			drawPos.y += 6;

			Header( painter, ref drawPos, "Sounds" );
			CountRows( painter, ref drawPos );
			drawPos.y += 6;

			Header( painter, ref drawPos, "Simulation" );
			RowStr( painter, ref drawPos, "Reverb", SoundSimulationSystem.snd_reverb_enable ? "on" : "off" );
			RowStr( painter, ref drawPos, "Occlusion", SoundSimulationSystem.snd_occlusion_enable ? "on" : "off" );
			RowStr( painter, ref drawPos, "Diffraction", SoundSimulationSystem.snd_diffraction_enable ? "on" : "off" );
			drawPos.y += 6;

			ReverbSection( painter, ref drawPos );
			SurfaceProbeSection( painter, ref drawPos, scene, listener );
			SoundTable( painter, ref drawPos, listener );

			pos.y += MathF.Max( 0, drawPos.y - startY );
		}

		static void FilterToScene( List<SoundHandle> handles, Scene scene )
		{
			if ( scene is null ) return;

			for ( int i = handles.Count - 1; i >= 0; i-- )
			{
				var h = handles[i];
				if ( h.Scene is not null && h.Scene != scene )
					handles.RemoveAt( i );
			}
		}

		static Listener GetPrimaryListener( Scene scene )
		{
			foreach ( var l in Listener.ActiveList )
				if ( l.Scene == scene ) return l;
			return null;
		}

		static void AddMixer( Mixer mixer, int depth )
		{
			_mixers.Add( (mixer, depth) );

			foreach ( var child in mixer.GetChildren() )
				AddMixer( child, depth + 1 );
		}

		static void MixerTable( Painter painter, ref Vector2 pos )
		{
			_mixers.Clear();
			if ( Mixer.Master is { } master )
				AddMixer( master, 0 );

			var scope = new TextRendering.Scope( "", Color.White, 13, Font, 600 ) { Outline = _outline };
			float nameWidth = 0, voicesWidth = 0;

			foreach ( var (mixer, depth) in _mixers )
			{
				nameWidth = MathF.Max( nameWidth, depth * Indent + Measure( painter, scope, mixer.Name ?? "?" ) );
				voicesWidth = MathF.Max( voicesWidth, Measure( painter, scope, $"{mixer.Meter.Current.VoiceCount} voices" ) );
			}

			var propWidth = Measure( painter, scope, "Vol 0.00" );

			foreach ( var (mixer, depth) in _mixers )
				MixerRow( painter, ref pos, mixer, depth, nameWidth, voicesWidth, propWidth );
		}

		static void MixerRow( Painter painter, ref Vector2 pos, Mixer mixer, int depth, float nameWidth, float voicesWidth, float propWidth )
		{
			const float height = 16;

			var frame = mixer.Meter.Current;
			var x = pos.x;
			var y = pos.y;
			var scope = new TextRendering.Scope( mixer.Name ?? "?", Color.White.WithAlpha( 0.85f ), 13, Font, 600 ) { Outline = _outline };

			Cell( painter, scope, ref x, y, nameWidth, height, depth * Indent );

			scope.Text = $"{frame.VoiceCount} voices";
			scope.TextColor = frame.VoiceCount > 0 ? Color.White : Color.White.WithAlpha( 0.4f );
			Cell( painter, scope, ref x, y, voicesWidth, height );

			LevelMeter( painter, new Rect( x, y + (height - 8) / 2, MeterWidth, 8 ), frame.MaxLevel );
			x += MeterWidth + Gap;

			void Prop( Painter painter, string label, float value, bool colorCode = false )
			{
				scope.Text = $"{label} {value:F2}";
				scope.TextColor = colorCode
					? OcclusionColor( value ).WithAlpha( 0.85f )
					: Color.White.WithAlpha( value < 1f ? 0.9f : 0.5f );
				Cell( painter, scope, ref x, y, propWidth, height );
			}

			Prop( painter, "Vol", mixer.Volume );
			Prop( painter, "Spa", mixer.Spatializing );
			Prop( painter, "Dst", mixer.DistanceAttenuation );
			Prop( painter, "Occ", mixer.Occlusion, colorCode: true );
			Prop( painter, "Air", mixer.AirAbsorption );

			pos.y += height;
		}

		static void LevelMeter( Painter painter, Rect rect, float level )
		{
			painter.Stroke = Stroke.None;
			painter.Fill = Color.White.WithAlpha( 0.1f );
			painter.Rect( rect );

			// dB scale: -60 dB (very quiet) to 0 dB (full)
			float db = level > 1e-6f ? 20f * MathF.Log10( level ) : -80f;
			float t = MathX.Remap( db, -60f, 0f, 0f, 1f ).Clamp( 0f, 1f );
			if ( t <= 0f ) return;

			painter.Fill = LevelColor( level );
			painter.Rect( rect with { Width = rect.Width * t } );
		}

		static void CountRows( Painter painter, ref Vector2 pos )
		{
			int total = 0, voiceless = 0, local = 0, occluded = 0, airAbs = 0;

			foreach ( var h in _handles )
			{
				total++;
				if ( !h.HasVoice ) voiceless++;
				if ( h.ListenLocal ) local++;
				if ( h.OcclusionEnabled ) occluded++;
				if ( h.AirAbsorption ) airAbs++;
			}

			Row( painter, ref pos, "Total", total );
			Row( painter, ref pos, "Over Voice Limit", voiceless );
			Row( painter, ref pos, "Listen Local", local );
			Row( painter, ref pos, "Occlusion", occluded );
			Row( painter, ref pos, "Air Absorption", airAbs );
		}

		static void ReverbSection( Painter painter, ref Vector2 pos )
		{
			var sys = SoundSimulationSystem.Current;
			if ( sys is null ) return;
			var snap = sys.ListenerRoom;
			if ( snap.MfpMeters <= 0f ) return;

			Header( painter, ref pos, "Listener Room" );

			var mt = snap.MaterialTone;
			float dc = snap.MfpMeters * MathF.Sqrt( snap.MfpMeters / MathF.Max( 90f * snap.DecayTime, 0.001f ) );
			RowStr( painter, ref pos, "T60 L / M / H", $"{snap.DecayTimeLow:F2}s  /  {snap.DecayTime:F2}s  /  {snap.DecayTimeHigh:F2}s" );
			RowStr( painter, ref pos, "Critical Distance", $"{dc:F2}m" );
			RowStr( painter, ref pos, "Mean Free Path", $"{snap.MfpMeters:F2}m" );
			RowStr( painter, ref pos, "Openness", $"{snap.Openness:F2}" );
			RowStr( painter, ref pos, "Material Tone L/M/H", $"{mt.Low:F2} / {mt.Mid:F2} / {mt.High:F2}" );
			pos.y += 6;
		}

		static void RowStr( Painter painter, ref Vector2 pos, string label, string value )
		{
			var rect = new Rect( pos, new Vector2( 560, 15 ) );
			var scope = new TextRendering.Scope( label, Color.White.WithAlpha( 0.8f ), 13, Font, 600 ) { Outline = _outline };
			DebugOverlay.DrawText( painter, scope, rect with { Width = 160 }, TextFlag.RightCenter );
			scope.TextColor = Color.White;
			scope.Text = value;
			DebugOverlay.DrawText( painter, scope, rect with { Left = rect.Left + 168, Width = 120 }, TextFlag.LeftCenter );
			pos.y += rect.Height;
		}

		static void SoundTable( Painter painter, ref Vector2 pos, Listener listener )
		{
			Header( painter, ref pos, "Active Sounds" );

			int count = Math.Min( _handles.Count, MaxSounds );
			var scope = new TextRendering.Scope( "", Color.White, 12, Font, 400 ) { Outline = _outline };
			float nameWidth = 0, mixerWidth = 0;

			for ( int i = 0; i < count; i++ )
			{
				nameWidth = MathF.Max( nameWidth, Measure( painter, scope, SoundName( _handles[i] ) ) );
				mixerWidth = MathF.Max( mixerWidth, Measure( painter, scope, MixerLabel( _handles[i] ) ) );
			}

			var columns = new SoundColumns(
				Measure( painter, scope, count.ToString() ),
				nameWidth,
				mixerWidth,
				Measure( painter, scope with { FontWeight = 600 }, "Diffraction" ) );

			for ( int i = 0; i < count; i++ )
				SoundRow( painter, ref pos, i + 1, _handles[i], listener, columns );

			if ( _handles.Count > count )
			{
				scope.Text = $"+{_handles.Count - count} more";
				scope.TextColor = Color.White.WithAlpha( 0.5f );
				var x = pos.x + columns.Index + Gap;
				Cell( painter, scope, ref x, pos.y, 0, 15 );
				pos.y += 15;
			}
		}

		static string SoundName( SoundHandle handle )
		{
			var name = string.IsNullOrEmpty( handle.Name ) ? "-" : handle.Name;
			return name.Length > MaxNameLength ? name[..(MaxNameLength - 1)] + "…" : name;
		}

		static string MixerLabel( SoundHandle handle ) => $"[{handle.GetEffectiveMixer()?.Name ?? "-"}]";

		static void SoundRow( Painter painter, ref Vector2 pos, int index, SoundHandle handle, Listener listener, in SoundColumns columns )
		{
			var model = listener is not null ? handle.GetDirectSoundModel( listener ) : null;
			var tx = handle.OcclusionEnabled && model is not null ? model.SmoothedTransmission : null;
			var diff = handle.OcclusionEnabled && model is not null ? model.SmoothedDiffraction : null;

			var x = pos.x;
			var scope = new TextRendering.Scope( index.ToString(), Color.White.WithAlpha( 0.8f ), 12, Font, 400 ) { Outline = _outline };
			Cell( painter, scope, ref x, pos.y, columns.Index, 15 );
			scope.Text = SoundName( handle );
			Cell( painter, scope, ref x, pos.y, columns.Name, 15 );
			scope.TextColor = Color.White.WithAlpha( 0.5f );
			scope.Text = MixerLabel( handle );
			Cell( painter, scope, ref x, pos.y, columns.Mixer, 15 );
			scope.TextColor = Color.White.WithAlpha( 0.6f );
			scope.Text = Flags( handle, model );
			Cell( painter, scope, ref x, pos.y, 0, 15 );
			pos.y += 15;

			if ( tx.HasValue )
			{
				SubRow( painter, ref pos, columns, "Occlusion",
					$"Low {tx.Value.Low:F2}  Mid {tx.Value.Mid:F2}  High {tx.Value.High:F2}  Walls {model.AvgWalls:F1}",
					OcclusionColor( tx.Value.Mid ) );
			}

			if ( diff.HasValue )
			{
				SubRow( painter, ref pos, columns, "Diffraction",
					$"Low {diff.Value.Low:F2}  Mid {diff.Value.Mid:F2}  High {diff.Value.High:F2}  Probes {model.LastDiffractionProbes}/{model.LastDiffractionRays}",
					OcclusionColor( diff.Value.Mid ) );
			}

			var sourceRoom = handle.SourceRoom;
			if ( sourceRoom.MfpMeters > 0f && !handle.ListenLocal )
			{
				float decayT = (sourceRoom.DecayTime / 3f).Clamp( 0f, 1f );
				var reverbColor = Color.Lerp( new Color( 0.4f, 1f, 1f ), new Color( 1f, 0.45f, 1f ), decayT );
				float dc = sourceRoom.MfpMeters * MathF.Sqrt( sourceRoom.MfpMeters / MathF.Max( 90f * sourceRoom.DecayTime, 0.001f ) );
				float distMeters = listener is not null ? handle.Position.Distance( listener.Position ) / 39.37f : 0f;
				SubRow( painter, ref pos, columns, "Reverb",
					$"T60 {sourceRoom.DecayTimeLow:F2}/{sourceRoom.DecayTime:F2}/{sourceRoom.DecayTimeHigh:F2}s    Dc {dc:F2}m  dist {distMeters:F2}m    Mix {sourceRoom.Mix:F2}",
					reverbColor );
			}
		}

		static void SubRow( Painter painter, ref Vector2 pos, in SoundColumns columns, string label, string value, Color color )
		{
			var x = pos.x + columns.Index + Gap;
			var sub = new TextRendering.Scope( label, color, 12, Font, 600 ) { Outline = _outline };
			Cell( painter, sub, ref x, pos.y, columns.SubLabel, 14 );
			sub.FontWeight = 400;
			sub.Text = value;
			Cell( painter, sub, ref x, pos.y, 0, 14 );
			pos.y += 14;
		}

		static void Cell( Painter painter, in TextRendering.Scope scope, ref float x, float y, float width, float height, float indent = 0 )
		{
			DebugOverlay.DrawText( painter, scope, new Rect( x + indent, y, MathF.Max( 0, width - indent ), height ), TextFlag.LeftCenter );
			x += width + Gap;
		}

		static float Measure( Painter painter, TextRendering.Scope scope, string text )
		{
			scope.Text = text;
			return DebugOverlay.MeasureText( painter, scope ).x;
		}

		static string Flags( SoundHandle h, DirectSoundModel model )
		{
			var sb = new System.Text.StringBuilder();
			void Add( string s ) { if ( sb.Length > 0 ) sb.Append( ' ' ); sb.Append( s ); }
			if ( h.OcclusionEnabled ) Add( "Occluded" );
			if ( h.AirAbsorption ) Add( "Air Absorption" );
			if ( h.ListenLocal ) Add( "Listen Local" );
			if ( h.Paused ) Add( "Paused" );
			else if ( !h.HasVoice ) Add( "No Voice" );
			return sb.Length > 0 ? sb.ToString() : "-";
		}

		static Color LevelColor( float level ) => level switch
		{
			> 0.5f => new Color( 1f, 0.3f, 0.3f ),  // > -6 dB
			> 0.1f => new Color( 1f, 0.7f, 0.2f ),  // > -20 dB
			> 0f => new Color( 0.4f, 0.9f, 0.4f ),
			_ => Color.White.WithAlpha( 0.3f )
		};

		internal static Color OcclusionColor( float occ ) => occ switch
		{
			> 0.8f => Color.White,
			> 0.4f => new Color( 1f, 0.7f, 0.2f ),
			_ => new Color( 1f, 0.35f, 0.35f )
		};

		static void Header( Painter painter, ref Vector2 pos, string label )
		{
			var rect = new Rect( pos, new Vector2( 560, 18 ) );
			var scope = new TextRendering.Scope( label, Color.White.WithAlpha( 0.9f ), 13, Font, 700 ) { Outline = _outline };
			DebugOverlay.DrawText( painter, scope, rect, TextFlag.LeftCenter );
			pos.y += 18;
		}

		static void Row( Painter painter, ref Vector2 pos, string label, int value )
		{
			var rect = new Rect( pos, new Vector2( 560, 15 ) );
			var scope = new TextRendering.Scope( label, Color.White.WithAlpha( 0.8f ), 13, Font, 600 ) { Outline = _outline };
			DebugOverlay.DrawText( painter, scope, rect with { Width = 160 }, TextFlag.RightCenter );
			scope.TextColor = value > 0 ? Color.White : Color.White.WithAlpha( 0.5f );
			scope.Text = value.ToString( "N0" );
			DebugOverlay.DrawText( painter, scope, rect with { Left = rect.Left + 168, Width = 80 }, TextFlag.LeftCenter );
			pos.y += rect.Height;
		}

		static void SurfaceProbeSection( Painter painter, ref Vector2 pos, Scene scene, Listener listener )
		{
			if ( listener is null ) return;

			var world = scene?.PhysicsWorld;
			if ( world is null || !world.IsValid() ) return;

			var origin = listener.Transform.Position;
			var forward = listener.Transform.Rotation.Forward;

			var tr = world.Trace.FromTo( origin, origin + forward * 8192f )
				.WithoutTags( "player", "trigger" )
				.Run();

			Header( painter, ref pos, "Looking At" );

			if ( !tr.Hit )
			{
				RowStr( painter, ref pos, "Surface", "(nothing)" );
				pos.y += 6;
				return;
			}

			var surface = tr.Surface?.AudioSurface ?? AudioSurface.Generic;
			var surfName = tr.Surface?.ResourceName ?? "(none)";
			var tx = AcousticMaterial.GetTransmission( surface );
			var refl = AcousticMaterial.GetReflectivity( surface );
#pragma warning disable CS0618
			var tags = tr.Tags is { Length: > 0 } ? string.Join( ", ", tr.Tags ) : "(none)";
#pragma warning restore CS0618
			var dist = tr.HitPosition.Distance( origin );

			RowStr( painter, ref pos, "Distance", $"{dist / 39.37f:F2} m" );
			RowStr( painter, ref pos, "Physics surf", surfName );
			RowStr( painter, ref pos, "Audio surface", $"{surface}" );
			RowStr( painter, ref pos, "Tags", tags );
			RowStr( painter, ref pos, "Transmission", $"Low:{tx.Low:F2}  Mid:{tx.Mid:F2}  High:{tx.High:F2}" );
			RowStr( painter, ref pos, "Reflectivity", $"Low:{refl.Low:F2}  Mid:{refl.Mid:F2}  High:{refl.High:F2}" );
			pos.y += 6;
		}
	}
}

// Draws 3D world-space markers for active sounds and handles demo-cycle convars.
internal sealed class AudioDebugWorldSystem : GameObjectSystem<AudioDebugWorldSystem>
{
	static readonly List<SoundHandle> _handles = new();

	public AudioDebugWorldSystem( Scene scene ) : base( scene )
	{
		Listen( Stage.StartUpdate, 0, DrawWorldMarkers, "AudioDebugWorldMarkers" );
	}

	void DrawWorldMarkers()
	{
		// Sound positions through walls - only for the dev tools' audio tab, which needs cheats
		if ( !Diagnostics.DevTools.IsShowing( "audio" ) ) return;

		var dbg = Scene.GetSystem<DebugOverlaySystem>();
		if ( dbg is null ) return;

		Sandbox.Audio.Listener listener = null;
		foreach ( var l in Sandbox.Audio.Listener.ActiveList )
			if ( l.Scene == Scene ) { listener = l; break; }

		_handles.Clear();
		SoundHandle.GetActive( _handles );

		foreach ( var handle in _handles )
		{
			if ( handle.Scene is null || handle.Scene != Scene ) continue;
			if ( handle.ListenLocal ) continue;

			var model = handle.OcclusionEnabled && listener is not null ? handle.GetDirectSoundModel( listener ) : null;
			var tx = model?.SmoothedTransmission;
			var diff = model?.SmoothedDiffraction;

			float mid = tx?.Mid ?? 1f;
			// Spectral color: R=low-freq, G=mid, B=high-freq transmission.
			// White = all bands open. Orange/red = only bass passes (thick wall). Black = fully blocked.
			var sphereColor = tx.HasValue
				? new Color( tx.Value.Low, tx.Value.Mid, tx.Value.High )
				: Color.White;

			// Text uses severity color (always readable) — spectral color is for the sphere only.
			var textColor = DebugOverlay.Audio.OcclusionColor( mid );

			// Skip sounds very close to the listener (footsteps, etc.) to avoid clutter.
			bool atListener = listener is not null && Vector3.DistanceBetween( handle.Position, listener.Position ) < 80f;

			// Sounds that are nearly fully blocked: draw a small red X instead of all the sphere visuals.
			bool fullyOccluded = tx.HasValue && mid < 0.05f;
			if ( fullyOccluded && !atListener )
			{
				const float XHalf = 6f;
				var xColor = new Color( 1f, 0.15f, 0.15f );
				var p = handle.Position;
				dbg.Line( p + new Vector3( -XHalf, -XHalf, 0 ), p + new Vector3( XHalf, XHalf, 0 ), xColor, overlay: true );
				dbg.Line( p + new Vector3( XHalf, -XHalf, 0 ), p + new Vector3( -XHalf, XHalf, 0 ), xColor, overlay: true );
				continue;
			}

			if ( !atListener )
				dbg.Sphere( new Sphere( handle.Position, 8f ), sphereColor, overlay: true );

			// Occlusion cage: a second sphere that grows outward with blockage — like walls closing in.
			// Faint when barely occluded, large red ring when heavily blocked.
			if ( tx.HasValue && !atListener && mid < 0.95f )
			{
				float blockage = 1f - mid;
				float cageRadius = 8f + blockage * 20f;
				var cageColor = Color.Lerp( new Color( 1f, 0.55f, 0.1f ), new Color( 1f, 0.1f, 0.1f ), blockage ).WithAlpha( blockage * 0.7f );
				dbg.Sphere( new Sphere( handle.Position, cageRadius ), cageColor, overlay: true );
			}

			// Reverb room sphere
			var room = handle.SourceRoom;
			Color reverbSphereColor = default;
			if ( room.Mix > 0f && !atListener )
			{
				const float UnitsPerMeter = 39.37f;
				float reverbRadius = room.MfpMeters * UnitsPerMeter;
				float reverbAlpha = (room.Mix * 2f).Clamp( 0.06f, 0.45f );
				float decayT = (room.DecayTime / 3f).Clamp( 0f, 1f );
				reverbSphereColor = Color.Lerp( new Color( 0.4f, 1f, 1f ), new Color( 1f, 0.45f, 1f ), decayT );
				dbg.Sphere( new Sphere( handle.Position, reverbRadius ), reverbSphereColor.WithAlpha( reverbAlpha ), overlay: true );
			}

			// 3D text — one line per feature, each colored to match its world-space visual.
			float textDist = listener is not null ? Vector3.DistanceBetween( handle.Position, listener.Position ) : 0f;
			if ( !atListener && textDist < 2048f )
			{
				const float LineH = 9f;
				var p = handle.Position + Vector3.Up * 14f;
				int line = 0;

				if ( !string.IsNullOrEmpty( handle.Name ) )
					dbg.Text( p + Vector3.Up * (LineH * line++), handle.Name, 18, color: textColor, overlay: true );

				if ( tx.HasValue )
					dbg.Text( p + Vector3.Up * (LineH * line++), $"Occ  Low:{tx.Value.Low:F2}  Mid:{tx.Value.Mid:F2}  High:{tx.Value.High:F2}  Walls:{model.AvgWalls:F1}", 18, color: textColor, overlay: true );

				if ( diff.HasValue )
					dbg.Text( p + Vector3.Up * (LineH * line++), $"Diff Low:{diff.Value.Low:F2}  Mid:{diff.Value.Mid:F2}  High:{diff.Value.High:F2}", 18, color: textColor, overlay: true );

				if ( room.MfpMeters > 0f )
					dbg.Text( p + Vector3.Up * (LineH * line), $"Reverb  Decay:{room.DecayTime:F2}s  Mix:{room.Mix:F2}  Openness:{room.Openness:F2}", 18, color: reverbSphereColor, overlay: true );
			}
		}
	}
}
