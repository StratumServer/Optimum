using System;
using System.Collections;
using System.Reflection;
using System.Runtime.InteropServices;
using Cairo;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.Desktop;
using OpenTK.Windowing.GraphicsLibraryFramework;
using SkiaSharp;
using Optimum.Tests;
using Xunit;

/// <summary>
/// A surface that is cleared and redrawn in place (a map canvas redrawn on every mouse move) must keep a bounded
/// recording, draw exactly what a fresh surface draws, and give caches a new version whenever its content changes.
/// The default run allows libcairo, where recordings must stay complete; the native-free lane repeats these tests
/// with libcairo denied, where the compaction applies.
/// </summary>
[Collection ("GUI metrics")]
public sealed class CairoRecorderCompactionTests
{
	const int Width = 32, Height = 24;

	static CairoRecorderCompactionTests () { _ = CairoAPI.Version; }

	static ImageSurface NewRecordedSurface ()
	{
		var surface = new ImageSurface (Format.Argb32, Width, Height);
		surface.BeginRecording ();
		return surface;
	}

	static bool Compacts (ImageSurface surface) => surface.IsManagedOnly && !CairoNativeGuard.NativeAllowed;

	static void Redraw (ImageSurface surface, int step, Action<Context> beforeClear = null, Action<Context> clear = null)
	{
		using var context = new Context (surface);
		beforeClear?.Invoke (context);
		if (clear != null) clear (context);
		else {
			context.SetSourceRGBA (0, 0, 0, 0);
			context.Operator = Operator.Source;
			context.Paint ();
		}
		context.Operator = Operator.Over;
		context.SetSourceRGBA (.2, .5, .8, 1);
		context.Rectangle (2 + step % 7, 3, 6, 5);
		context.Fill ();
	}

	static int CommandCount (ImageSurface surface)
	{
		using SurfaceRecorderSnapshot snapshot = surface.CaptureRecordedSource ();
		return snapshot.Generation;
	}

	static long Version (ImageSurface surface)
	{
		using SurfaceRecorderSnapshot snapshot = surface.CaptureRecordedSource ();
		return snapshot.Version;
	}

	[Fact]
	public void SurfaceRedrawnInPlaceKeepsOneFrameAndDrawsLikeAFreshSurface ()
	{
		using ImageSurface reused = NewRecordedSurface ();
		Redraw (reused, 0);
		int firstFrame = CommandCount (reused);
		for (int step = 1; step < 40; step++) Redraw (reused, step);

		if (Compacts (reused)) Assert.Equal (firstFrame, CommandCount (reused));
		else Assert.True (CommandCount (reused) > firstFrame * 30);

		using ImageSurface fresh = NewRecordedSurface ();
		Redraw (fresh, 39);
		Assert.Equal (CairoRecorderParityTests.RenderSkia (fresh, Width, Height), CairoRecorderParityTests.RenderSkia (reused, Width, Height));
	}

	// A SOURCE paint below full alpha is not recorded at all (see RecordDrawing), so it has no case here.
	public static TheoryData<string> PaintsThatKeepEarlierCommands => new () { "clip", "over", "surface-source", "group" };

	[Theory]
	[MemberData (nameof (PaintsThatKeepEarlierCommands))]
	public void PaintThatCanShowEarlierPixelsKeepsTheRecording (string kind)
	{
		using var source = new ImageSurface (Format.Argb32, 4, 4);
		Action<Context> clear = kind switch {
			"clip" => context => { context.Rectangle (0, 0, Width, Height - 1); context.Clip (); context.SetSourceRGBA (0, 0, 0, 0); context.Operator = Operator.Source; context.Paint (); context.ResetClip (); },
			"over" => context => { context.SetSourceRGBA (1, 1, 1, 1); context.Operator = Operator.Over; context.Paint (); },
			"surface-source" => context => { context.SetSourceSurface (source, 0, 0); context.Operator = Operator.Source; context.Paint (); },
			"group" => context => { context.PushGroup (); context.SetSourceRGBA (0, 0, 0, 0); context.Operator = Operator.Source; context.Paint (); context.PopGroupToSource (); context.Operator = Operator.Over; context.Paint (); },
			_ => throw new ArgumentOutOfRangeException (nameof (kind))
		};
		using ImageSurface reused = NewRecordedSurface ();
		Redraw (reused, 0, clear: clear);
		// With libcairo allowed, a group can move the surface to libcairo: then there is no recording left to cut.
		if (reused.RecordingState != SurfaceRecordingState.Recording) return;
		int firstFrame = CommandCount (reused);
		for (int step = 1; step < 10; step++) Redraw (reused, step, clear: clear);
		Assert.True (CommandCount (reused) > firstFrame * 5, kind + ": " + CommandCount (reused) + " commands after 10 frames of " + firstFrame);
	}

	[Fact]
	public void ClearOperatorPaintAlsoStartsANewFrame ()
	{
		using ImageSurface reused = NewRecordedSurface ();
		Action<Context> clear = context => { context.Operator = Operator.Clear; context.Paint (); };
		Redraw (reused, 0, clear: clear);
		int firstFrame = CommandCount (reused);
		for (int step = 1; step < 20; step++) Redraw (reused, step, clear: clear);
		if (Compacts (reused)) Assert.Equal (firstFrame, CommandCount (reused));

		using ImageSurface fresh = NewRecordedSurface ();
		Redraw (fresh, 19, clear: clear);
		Assert.Equal (CairoRecorderParityTests.RenderSkia (fresh, Width, Height), CairoRecorderParityTests.RenderSkia (reused, Width, Height));
	}

	[Fact]
	public void VersionChangesWithContentEvenWhenTheCommandCountRepeats ()
	{
		using ImageSurface reused = NewRecordedSurface ();
		Redraw (reused, 0);
		long first = Version (reused);
		Assert.Equal (first, Version (reused));
		int commands = CommandCount (reused);
		Redraw (reused, 3);
		Assert.NotEqual (first, Version (reused));
		if (Compacts (reused)) Assert.Equal (commands, CommandCount (reused));
	}

	[Fact]
	public void ExposedPixelsAreSharedWhileUnchangedAndCopiedAgainAfterAWrite ()
	{
		if (CairoNativeGuard.NativeAllowed) return; // the libcairo backend owns exposed pixels there
		using var image = new ImageSurface (Format.Argb32, 4, 4);
		Marshal.Copy (new byte[] { 0, 0, 255, 255 }, 0, image.DataPtr, 4);
		using SurfaceRecorderSnapshot first = image.CaptureRecordedSource ();
		using SurfaceRecorderSnapshot second = image.CaptureRecordedSource ();
		Assert.Equal (first.Version, second.Version);
		Assert.Same (Pixels (first), Pixels (second));

		// Written through the pointer taken earlier, without MarkDirty: the next capture must still see it.
		Marshal.WriteByte (image.DataPtr, 0, 255);
		using SurfaceRecorderSnapshot third = image.CaptureRecordedSource ();
		Assert.NotEqual (second.Version, third.Version);
		Assert.NotSame (Pixels (second), Pixels (third));
		Assert.Equal ((byte)255, Pixels (third)[0]);
		Assert.Equal ((byte)0, Pixels (second)[0]);

		// A copy made without reuse (a surface finalized while still used as a source) must not lend its id to the
		// stored copy: the pixels return to the stored copy's content, and the version must still move.
		SurfaceRecorder recorder = image.BeginRecording ();
		Marshal.WriteByte (image.DataPtr, 0, 7);
		using SurfaceRecorderSnapshot unshared = recorder.CaptureSnapshot (reuseExposedPixels: false);
		Marshal.WriteByte (image.DataPtr, 0, 255);
		using SurfaceRecorderSnapshot back = image.CaptureRecordedSource ();
		Assert.Same (Pixels (third), Pixels (back));
		Assert.NotEqual (unshared.Version, back.Version);
	}

	[Fact]
	public void SourcePatternsOfEarlierFramesAreReleased ()
	{
		using var stamp = new ImageSurface (Format.Argb32, 4, 4);
		Marshal.Copy (new byte[] { 0, 255, 0, 255 }, 0, stamp.DataPtr, 4);
		using ImageSurface reused = NewRecordedSurface ();
		for (int step = 0; step < 30; step++) {
			Redraw (reused, step);
			using var context = new Context (reused);
			context.SetSourceSurface (stamp, step % 5, 2);
			context.Paint ();
		}
		if (Compacts (reused)) Assert.True (ResourceCount (reused) < 10, ResourceCount (reused) + " resources kept after 30 frames");

		using ImageSurface fresh = NewRecordedSurface ();
		Redraw (fresh, 29);
		using (var context = new Context (fresh)) { context.SetSourceSurface (stamp, 29 % 5, 2); context.Paint (); }
		Assert.Equal (CairoRecorderParityTests.RenderSkia (fresh, Width, Height), CairoRecorderParityTests.RenderSkia (reused, Width, Height));
	}

	static void Clear (Context context)
	{
		context.Save ();
		context.SetSourceRGBA (0, 0, 0, 0);
		context.Operator = Operator.Source;
		context.Paint ();
		context.Restore ();
	}

	static LinearGradient Gradient ()
	{
		var gradient = new LinearGradient (0, 0, Width, 0);
		gradient.AddColorStop (0, new Color (1, 0, 0, 1));
		gradient.AddColorStop (1, new Color (0, 0, 1, 1));
		return gradient;
	}

	static void FillGradientRectangle (Context context)
	{
		context.Rectangle (3, 4, 20, 9);
		context.Fill ();
	}

	static byte[] FreshGradientRectangle ()
	{
		using ImageSurface fresh = NewRecordedSurface ();
		using (var context = new Context (fresh)) {
			using LinearGradient gradient = Gradient ();
			context.SetSource (gradient);
			FillGradientRectangle (context);
		}
		return CairoRecorderParityTests.RenderSkia (fresh, Width, Height);
	}

	[Fact]
	public void SourceSetBeforeARepaintStillDrawsAfterIt ()
	{
		using ImageSurface reused = NewRecordedSurface ();
		using (var context = new Context (reused)) {
			using LinearGradient gradient = Gradient ();
			context.SetSource (gradient);
			for (int frame = 0; frame < 3; frame++) Clear (context);
			FillGradientRectangle (context);
		}
		Assert.Equal (FreshGradientRectangle (), CairoRecorderParityTests.RenderSkia (reused, Width, Height));
	}

	[Fact]
	public void SourceOfASecondContextSurvivesARepaintByTheFirst ()
	{
		using ImageSurface reused = NewRecordedSurface ();
		using var painter = new Context (reused);
		using var holder = new Context (reused);
		using (LinearGradient gradient = Gradient ()) holder.SetSource (gradient);
		for (int frame = 0; frame < 3; frame++) Clear (painter);
		FillGradientRectangle (holder);
		holder.Dispose ();
		painter.Dispose ();
		// With libcairo allowed, a second context moves the surface to libcairo, which keeps every command anyway.
		if (reused.RecordingState != SurfaceRecordingState.Recording) return;
		Assert.Equal (FreshGradientRectangle (), CairoRecorderParityTests.RenderSkia (reused, Width, Height));
	}

	[Fact]
	public void SourceTakenWithGetSourceStillDrawsAfterARepaint ()
	{
		using ImageSurface reused = NewRecordedSurface ();
		using (var context = new Context (reused)) {
			using (LinearGradient gradient = Gradient ()) context.SetSource (gradient);
			using Pattern taken = context.GetSource ();
			context.SetSourceRGB (0, 1, 0);
			for (int frame = 0; frame < 3; frame++) Clear (context);
			context.SetSource (taken);
			FillGradientRectangle (context);
		}
		Assert.Equal (FreshGradientRectangle (), CairoRecorderParityTests.RenderSkia (reused, Width, Height));
	}

	[Fact]
	public void FontsSetOnEveryFrameDoNotAccumulate ()
	{
		static void DrawFrame (ImageSurface surface, int frame)
		{
			using var context = new Context (surface);
			Clear (context);
			context.SelectFontFace ("Sans", FontSlant.Normal, FontWeight.Bold);
			using (FontFace face = context.GetContextFontFace ()) context.SetContextFontFace (face);
			using (ScaledFont font = context.GetScaledFont ()) context.SetScaledFont (font);
			context.SetFontSize (10);
			context.SetSourceRGB (0, 0, 0);
			context.MoveTo (2, 14);
			context.ShowText ("map " + frame);
			// Text after a repaint in the same context still uses the font state set before it.
			Clear (context);
			context.MoveTo (2, 14);
			context.ShowText ("map " + frame);
		}
		using ImageSurface reused = NewRecordedSurface ();
		for (int frame = 0; frame < 30; frame++) DrawFrame (reused, frame);
		if (Compacts (reused)) Assert.True (ResourceCount (reused) < 10, ResourceCount (reused) + " resources kept after 30 frames");
		if (reused.RecordingState != SurfaceRecordingState.Recording) return; // moved to libcairo
		using ImageSurface fresh = NewRecordedSurface ();
		DrawFrame (fresh, 29);
		byte[] expected = CairoRecorderParityTests.RenderSkia (fresh, Width, Height);
		Assert.Contains (expected, value => value != 0);
		Assert.Equal (expected, CairoRecorderParityTests.RenderSkia (reused, Width, Height));
	}

	[Fact]
	public void FontFaceSetOnceStillDrawsAfterRepaints ()
	{
		static void Draw (ImageSurface surface, int repaints)
		{
			using var context = new Context (surface);
			context.SelectFontFace ("Sans", FontSlant.Italic, FontWeight.Bold);
			using (FontFace face = context.GetContextFontFace ()) context.SetContextFontFace (face);
			context.SetFontSize (11);
			for (int frame = 0; frame < repaints; frame++) Clear (context);
			using (FontFace face = context.GetContextFontFace ()) Assert.Equal (Status.Success, face.Status);
			context.SetSourceRGB (0, 0, 0);
			context.MoveTo (2, 15);
			context.ShowText ("Ag map");
		}
		using ImageSurface reused = NewRecordedSurface ();
		Draw (reused, 5);
		if (reused.RecordingState != SurfaceRecordingState.Recording) return; // moved to libcairo
		using ImageSurface fresh = NewRecordedSurface ();
		Draw (fresh, 0);
		byte[] expected = CairoRecorderParityTests.RenderSkia (fresh, Width, Height);
		Assert.Contains (expected, value => value != 0);
		Assert.Equal (expected, CairoRecorderParityTests.RenderSkia (reused, Width, Height));
	}

	[Fact]
	public void VersionChangesWithTheDeviceOffset ()
	{
		using ImageSurface reused = NewRecordedSurface ();
		Redraw (reused, 0);
		long before = Version (reused);
		reused.DeviceOffset = new PointD (3, 2);
		if (reused.RecordingState != SurfaceRecordingState.Recording) return; // moved to libcairo
		Assert.NotEqual (before, Version (reused));
	}

	[GlContextFact]
	public void GpuSourceCacheRendersTheNewFrameOfARepaintedSurface ()
	{
		GLFWProvider.CheckForMainThread = false;
		using var window = new NativeWindow (new NativeWindowSettings {
			StartVisible = false, APIVersion = new Version (3, 3), Profile = ContextProfile.Core,
			Flags = ContextFlags.ForwardCompatible, ClientSize = new OpenTK.Mathematics.Vector2i (16, 16),
		});
		window.MakeCurrent ();
		using GRGlInterface glInterface = GRGlInterface.Create ();
		using GRContext gpu = GRContext.CreateGl (glInterface);
		Assert.NotNull (gpu);
		var cache = new RecordedGpuBlur (gpu);
		try {
			using ImageSurface reused = NewRecordedSurface ();
			Action<Context> clear = context => { context.Operator = Operator.Clear; context.Paint (); };
			Redraw (reused, 0, clear: clear);
			// Both frames have the same number of commands once the first is discarded.
			for (int step = 1; step <= 2; step++) {
				Redraw (reused, step, clear: clear);
				using SurfaceRecorderSnapshot snapshot = reused.CaptureRecordedSource ();
				SKImage image = cache.RenderSource (snapshot, out bool owned);
				try {
					using SKImage raster = image.ToRasterImage (true);
					using SKBitmap bitmap = SKBitmap.FromImage (raster);
					int x = 2 + step % 7;
					Assert.NotEqual (0, bitmap.GetPixel (x, 5).Alpha);
					Assert.Equal (0, bitmap.GetPixel (x - 1, 5).Alpha);
				} finally { if (owned) image.Dispose (); }
			}
		} finally { cache.Dispose (); }
	}

	static byte[] Pixels (SurfaceRecorderSnapshot snapshot) =>
		(byte[])typeof (SurfaceRecorderSnapshot).GetField ("pixels", BindingFlags.Instance | BindingFlags.NonPublic).GetValue (snapshot);

	static int ResourceCount (ImageSurface surface) =>
		((ICollection)typeof (SurfaceRecorder).GetField ("resources", BindingFlags.Instance | BindingFlags.NonPublic).GetValue (surface.BeginRecording ())).Count;
}
