using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace Cairo
{
	// Cairo supplies font selection, metrics and double-precision path construction.
	// Only immutable geometry/source snapshots cross into the Skia renderer.
	internal sealed class RecordedGuiDrawing : IDisposable
	{
		internal SKPath Path;
		internal SKPaint Paint;
		internal SKFont TextFont;
		internal SKTextBlob TextBlob;
		internal SKImage TextCoverage;
		internal PointD TextCoverageOrigin;
		internal string Text;
		internal float TextX, TextY;
		internal SKRect? TextInkClip;
		internal SKMatrix Matrix;
		internal RecordedGuiClip[] Clips;
		internal bool PaintAll;
		internal bool IsTextPath;
		bool saturate;
		SKImage image;
		SKImage maskImage;
		RecordedGuiDrawing maskPatternDrawing;
		Pattern maskReplayPattern;
		float maskX, maskY;
		SurfaceRecorderSnapshot sourceSnapshot;
		SKShaderTileMode sourceTile;
		SKFilterMode sourceFilter;
		Matrix sourcePatternMatrix;
		Extend sourceExtend;
		SKMatrix sourceTransform;
		bool usePixmanNearest;
		int pixmanScaleX, pixmanScaleY, pixmanTranslateX, pixmanTranslateY;
		SKShader shader;
		SKPathEffect dash;
		float[] dashIntervals;
		float dashOffset;
		Pattern nativeSource;
		(double Red, double Green, double Blue, double Alpha) deferredSolidSource;
		bool hasDeferredSolidSource;
		ImageSurface nativeImage;
		Matrix nativeSourceMatrix;
		static SKRuntimeEffect pixmanNearestEffect;
		static readonly object pixmanNearestEffectLock = new object();

		static bool TryGetPixmanNearestTransform(Matrix pattern, SKRect bounds, int targetWidth, int targetHeight,
			out int scaleX, out int scaleY, out int translateX, out int translateY)
		{
			scaleX = scaleY = translateX = translateY = 0;
			if (pattern is null || targetWidth <= 0 || targetHeight <= 0 || pattern.Xx <= 0 || pattern.Yy <= 0 || pattern.Xy != 0 || pattern.Yx != 0 ||
				!float.IsFinite(bounds.Left) || !float.IsFinite(bounds.Top) || !float.IsFinite(bounds.Right) || !float.IsFinite(bounds.Bottom)) return false;
			double left = Math.Floor(Math.Max(0, bounds.Left)), top = Math.Floor(Math.Max(0, bounds.Top));
			double right = Math.Ceiling(Math.Min(targetWidth, bounds.Right)), bottom = Math.Ceiling(Math.Min(targetHeight, bounds.Bottom));
			if (right <= left || bottom <= top || left < -32767 || right > 32767 || top < -32767 || bottom > 32767) return false;
			double centerX = (left + right) * 0.5, centerY = (top + bottom) * 0.5;
			long fixedScaleX = (long)Math.Round(pattern.Xx * 65536d, MidpointRounding.ToEven);
			long fixedScaleY = (long)Math.Round(pattern.Yy * 65536d, MidpointRounding.ToEven);
			long fixedTranslateX = (long)Math.Round(pattern.X0 * 65536d + centerX * (pattern.Xx * 65536d - fixedScaleX), MidpointRounding.ToEven);
			long fixedTranslateY = (long)Math.Round(pattern.Y0 * 65536d + centerY * (pattern.Yy * 65536d - fixedScaleY), MidpointRounding.ToEven);
			if (fixedScaleX <= 0 || fixedScaleX > 65535 || fixedScaleY <= 0 || fixedScaleY > 65535 ||
				fixedTranslateX < int.MinValue || fixedTranslateX > int.MaxValue || fixedTranslateY < int.MinValue || fixedTranslateY > int.MaxValue) return false;
			double maxCoordinateX = Math.Max(Math.Abs(left), Math.Abs(right));
			double maxCoordinateY = Math.Max(Math.Abs(top), Math.Abs(bottom));
			if (maxCoordinateX * fixedScaleX + Math.Abs(fixedTranslateX) + fixedScaleX >= int.MaxValue ||
				maxCoordinateY * fixedScaleY + Math.Abs(fixedTranslateY) + fixedScaleY >= int.MaxValue) return false;
			scaleX = (int)fixedScaleX; scaleY = (int)fixedScaleY;
			translateX = (int)fixedTranslateX; translateY = (int)fixedTranslateY;
			return true;
		}

		static SKShader CreatePixmanNearestShader(SKImage image, SKShaderTileMode tile, int scaleX, int scaleY, int translateX, int translateY)
		{
			SKRuntimeEffect effect = pixmanNearestEffect;
			if (effect == null) {
				lock (pixmanNearestEffectLock) {
					effect = pixmanNearestEffect;
					if (effect == null) {
						const string source = @"
uniform shader sourceImage;
uniform int scaleX;
uniform int scaleY;
uniform int translateX;
uniform int translateY;
int floorFixed(int value) {
    return (value - (value < 0 ? 65535 : 0)) / 65536;
}
half4 main(float2 p) {
    int x = int(floor(p.x));
    int y = int(floor(p.y));
    int sx = floorFixed(x * scaleX + (scaleX + 1) / 2 + translateX - 1);
    int sy = floorFixed(y * scaleY + (scaleY + 1) / 2 + translateY - 1);
    return sourceImage.eval(float2(float(sx) + 0.5, float(sy) + 0.5));
}";
						pixmanNearestEffect = effect = SKRuntimeEffect.CreateShader(source, out _);
					}
				}
			}
			if (effect == null) return null;
			using var sourceShader = image.ToShader(tile, tile, new SKSamplingOptions(SKFilterMode.Nearest));
			var uniforms = new SKRuntimeEffectUniforms(effect) {
				["scaleX"] = scaleX, ["scaleY"] = scaleY,
				["translateX"] = translateX, ["translateY"] = translateY
			};
			var children = new SKRuntimeEffectChildren(effect) { ["sourceImage"] = sourceShader };
			return effect.ToShader(uniforms, children);
		}
		static SKImage gammaInverseTable;

		internal static RecordedGuiDrawing Capture(ManagedGraphicsState context, int targetWidth, int targetHeight, bool stroke, bool paintAll,
		RecordedGuiClip[] clips, SKPath textPath = null, double alpha = 1, Matrix sourceMatrix = null, SurfaceRecorderSnapshot sourceSnapshot = null,
			string text = null, SKFont textFont = null, SKTextBlob textBlob = null, float textX = 0, float textY = 0,
			SKRect? textInkClip = null, ImageSurface maskSurface = null, Pattern maskPattern = null,
			RecordedSurfaceSource maskBinding = null, double maskX = 0, double maskY = 0)
		{
			using var profile = SurfaceRecordingDiagnostics.Profile(SurfaceRecordingDiagnostics.ProfileStage.DrawingCapture);
			RecordedGuiDrawing result;
			using (SurfaceRecordingDiagnostics.Profile(SurfaceRecordingDiagnostics.ProfileStage.CaptureState))
				result = new RecordedGuiDrawing { Clips = clips, Matrix = ToSkia(context.Matrix), PaintAll = paintAll, sourceSnapshot = sourceSnapshot,
					Text = text, TextFont = textFont, TextBlob = textBlob, TextX = textX, TextY = textY, TextInkClip = textInkClip,
					maskX = (float)maskX, maskY = (float)maskY };
			try {
				if (maskSurface != null) result.maskImage = CaptureMask(maskSurface);
				if (maskPattern != null) {
					result.maskReplayPattern = maskPattern.CloneForRecorder();
					ManagedGraphicsState maskState = context.CloneForGroup();
					maskState.SetSource(maskPattern, maskBinding);
					result.maskPatternDrawing = Capture(maskState, targetWidth, targetHeight, false, true, clips,
						sourceMatrix: maskState.SourceMatrix, sourceSnapshot: maskBinding?.Capture());
				}
				result.Path = textPath ?? (paintAll || textFont != null || textBlob != null ? null :
					context.Antialias == Antialias.None && context.HasCurves ? CopyFlatPath(context) : CopyPath(context));
				result.IsTextPath = result.Path != null && (textPath != null || context.HasTextPath);
				using (SurfaceRecordingDiagnostics.Profile(SurfaceRecordingDiagnostics.ProfileStage.CaptureState)) {
					if (result.Path != null) result.Path.FillType = context.FillRule == FillRule.EvenOdd ? SKPathFillType.EvenOdd : SKPathFillType.Winding;
					result.Paint = new SKPaint {
						IsAntialias = context.Antialias != Cairo.Antialias.None,
						Style = stroke ? SKPaintStyle.Stroke : SKPaintStyle.Fill,
						StrokeWidth = (float)context.LineWidth,
						StrokeMiter = (float)context.MiterLimit,
						StrokeCap = (SKStrokeCap)(int)context.LineCap,
						StrokeJoin = (SKStrokeJoin)(int)context.LineJoin,
						BlendMode = Blend(context.Operator)
					};
					result.saturate = context.Operator == Operator.Saturate;
					if (result.saturate) result.Paint.Blender = RecordedCairoSaturate.Blender;
				}
				if (stroke) result.SetDash(context);
				if (stroke && result.Paint.StrokeWidth > 0) {
					var outline = RecordedPreparationCache.StrokeOutline(result.Path, result.Paint, result.dashIntervals, result.dashOffset);
					if (outline != null) {
						result.Path.Dispose(); result.Path = outline;
						result.Paint.Style = SKPaintStyle.Fill;
						result.Paint.PathEffect = null;
					}
				}
				using (SurfaceRecordingDiagnostics.Profile(SurfaceRecordingDiagnostics.ProfileStage.SourceCapture)) {
				Pattern source = context.SourcePattern;
				SurfacePattern nearestSurface = source as SurfacePattern;
				result.usePixmanNearest = !stroke && !paintAll && result.Path != null &&
					clips != null && clips.Length == 0 && maskSurface is null && maskPattern is null &&
					(sourceMatrix is null || sourceMatrix.IsIdentity()) && context.Matrix.IsIdentity() &&
					nearestSurface != null && nearestSurface.Filter == Filter.Nearest &&
					TryGetPixmanNearestTransform(source.Matrix, result.Path.Bounds, targetWidth, targetHeight, out result.pixmanScaleX, out result.pixmanScaleY,
						out result.pixmanTranslateX, out result.pixmanTranslateY);
				result.SetSource(source, context.SourceColor, alpha, sourceMatrix, context, targetWidth, targetHeight);
				if (sourceSnapshot == null) result.FreezeSource(source, context.SourceColor);
				else {
				result.sourcePatternMatrix = (Matrix)source.Matrix.Clone();
				result.sourceExtend = source.Extend;
				}
				}
				result.nativeSourceMatrix = sourceMatrix is null ? context.Matrix : (Matrix)sourceMatrix.Clone();
				return result;
			} catch { result.Dispose(); throw; }
		}

		internal void Replay(Context context, Action<Context> operation)
		{
			context.Save();
			Pattern replaySource = null;
			bool ownsReplaySource = false;
			try {
				Matrix drawMatrix = context.Matrix;
				context.Matrix = nativeSourceMatrix;
				if (sourceSnapshot != null && nativeImage == null) {
					nativeImage = ImageSurface.CreateNativeCompatibilitySurface(sourceSnapshot.PixelFormat, sourceSnapshot.Width, sourceSnapshot.Height);
					sourceSnapshot.ReplayNative(nativeImage.NativeHandleForMetadata);
					var pattern = new SurfacePattern(nativeImage) { Matrix = sourcePatternMatrix, Extend = sourceExtend, Filter = sourceFilter == SKFilterMode.Nearest ? Filter.Nearest : Filter.Bilinear };
					nativeSource?.Dispose(); nativeSource = pattern;
				}
				replaySource = nativeSource;
				if (replaySource == null && hasDeferredSolidSource) {
					replaySource = new SolidPattern (deferredSolidSource.Red, deferredSolidSource.Green, deferredSolidSource.Blue, deferredSolidSource.Alpha);
					ownsReplaySource = true;
				}
				context.SetSource(replaySource);
				context.Matrix = drawMatrix;
				if (maskReplayPattern == null) operation(context);
				else context.Mask(maskReplayPattern);
			} finally { if (ownsReplaySource) replaySource.Dispose (); context.Restore(); }
		}

		void FreezeSource(Pattern source, (double Red, double Green, double Blue, double Alpha) color)
		{
		using var profile = SurfaceRecordingDiagnostics.Profile(SurfaceRecordingDiagnostics.ProfileStage.SourceFreeze);
		if (source == null) { deferredSolidSource = color; hasDeferredSolidSource = true; return; }
		if (source.IsManagedSolidPattern) { nativeSource = source.CloneForRecorder(); return; }
		if (source.ManagedGradient != null) { nativeSource = source.CloneForRecorder(); return; }
		IntPtr h = source.NativeHandleForRecorder;
			switch (NativeMethods.cairo_pattern_get_type(h)) {
			case PatternType.Solid:
				NativeMethods.cairo_pattern_get_rgba(h, out double r, out double g, out double b, out double a);
				nativeSource = new SolidPattern(r, g, b, a); break;
			case PatternType.Linear:
				NativeMethods.cairo_pattern_get_linear_points(h, out double x0, out double y0, out double x1, out double y1);
				nativeSource = new LinearGradient(x0, y0, x1, y1); break;
			case PatternType.Radial:
				NativeMethods.cairo_pattern_get_radial_circles(h, out double cx0, out double cy0, out double r0, out double cx1, out double cy1, out double r1);
				nativeSource = new RadialGradient(cx0, cy0, r0, cx1, cy1, r1); break;
			case PatternType.Surface:
				NativeMethods.cairo_pattern_get_surface(h, out IntPtr surface);
				int width = NativeMethods.cairo_image_surface_get_width(surface), height = NativeMethods.cairo_image_surface_get_height(surface);
				Format format = NativeMethods.cairo_image_surface_get_format(surface);
				nativeImage = ImageSurface.CreateNativeCompatibilitySurface(format, width, height);
				int inputStride = NativeMethods.cairo_image_surface_get_stride(surface);
				int outputStride = nativeImage.Stride;
				var row = new byte[checked(width * 4)];
				IntPtr input = NativeMethods.cairo_image_surface_get_data(surface), output = nativeImage.DataPtr;
				for (int y = 0; y < height; y++) { Marshal.Copy(IntPtr.Add(input, y * inputStride), row, 0, row.Length); Marshal.Copy(row, 0, IntPtr.Add(output, y * outputStride), row.Length); }
				nativeImage.MarkDirty();
				nativeSource = new SurfacePattern(nativeImage) { Filter = ((SurfacePattern)source).Filter }; break;
			default: throw new NotSupportedException("Cannot freeze source pattern.");
			}
			if (nativeSource is Gradient gradient) {
				NativeMethods.cairo_pattern_get_color_stop_count(h, out int count);
				for (int i = 0; i < count; i++) {
					NativeMethods.cairo_pattern_get_color_stop_rgba(h, i, out double offset, out double cr, out double cg, out double cb, out double ca);
					gradient.AddColorStop(offset, new Color(cr, cg, cb, ca));
				}
			}
			nativeSource.Matrix = source.Matrix; nativeSource.Extend = source.Extend;
		}

		void SetDash(ManagedGraphicsState context)
		{
		double[] values = context.GetDashes();
		int count = values.Length;
		if (count == 0) return;
		var intervals = new float[count % 2 == 0 ? count : count * 2];
		for (int i = 0; i < intervals.Length; i++) intervals[i] = (float)values[i % count];
		dashIntervals = intervals; dashOffset = (float)context.DashOffset;
		dash = SKPathEffect.CreateDash(intervals, dashOffset); Paint.PathEffect = dash;
		}

		void SetSource(Pattern pattern, (double Red, double Green, double Blue, double Alpha) color, double alpha, Matrix sourceMatrix, ManagedGraphicsState context, int targetWidth, int targetHeight)
		{
		using var profile = SurfaceRecordingDiagnostics.Profile(SurfaceRecordingDiagnostics.ProfileStage.SourceShader);
		IntPtr handle = pattern == null ? IntPtr.Zero : pattern.NativeHandleForRecorder;
		ManagedGradientSource managedGradient = pattern?.ManagedGradient;
		PatternType type = pattern == null ? PatternType.Solid : pattern.IsManagedSolidPattern ? PatternType.Solid : managedGradient != null ? managedGradient.Type : pattern is SurfacePattern surfacePattern && surfacePattern.IsManagedSource ? PatternType.Surface : NativeMethods.cairo_pattern_get_type(handle);
		if (type == PatternType.Solid) {
		double r, g, b, a;
		if (pattern == null) { r = color.Red; g = color.Green; b = color.Blue; a = color.Alpha; }
		else if (pattern.IsManagedSolidPattern) { r = pattern.ManagedSolidColor.R; g = pattern.ManagedSolidColor.G; b = pattern.ManagedSolidColor.B; a = pattern.ManagedSolidColor.A; }
		else NativeMethods.cairo_pattern_get_rgba(handle, out r, out g, out b, out a);
				// Cairo quantizes premultiplied solid channels to 16 bits, then
				// Pixman takes the high byte. Quantizing straight RGBA first
				// changes low-alpha inputs that partial blur can amplify.
				Paint.ColorF = SolidColor(r, g, b, a * Math.Max(0, Math.Min(1, alpha)));
				return;
			}
			SKMatrix matrix = ToSkia(pattern.Matrix);
			if (!matrix.TryInvert(out SKMatrix inverse)) throw new InvalidOperationException("Singular source pattern matrix.");
			if (sourceMatrix is not null) {
				if (!Matrix.TryInvert(out SKMatrix drawInverse)) throw new NotSupportedException("Singular drawing transform.");
				inverse = SKMatrix.Concat(SKMatrix.Concat(drawInverse, ToSkia(sourceMatrix)), inverse);
			}
			SKShaderTileMode tile = Tile(pattern.Extend);
			if (type == PatternType.Linear || type == PatternType.Radial) {
				var bindingInverse = (Matrix)(sourceMatrix ?? context.Matrix).Clone();
				bindingInverse.Invert();
				var patternFromDevice = Cairo.Matrix.Multiply(bindingInverse, pattern.Matrix);
				shader = RecordedCairoGradient.Create(handle, type, pattern.Extend, SKMatrix.Identity, patternFromDevice,
				targetWidth, targetHeight, out image, managedGradient);
				// Gradient parameters are evaluated in device coordinates, preserving double source binding.
				if (!Matrix.TryInvert(out inverse)) throw new NotSupportedException("Singular drawing transform.");
			} else if (type == PatternType.Surface && sourceSnapshot != null) {
				sourceTile = tile; sourceFilter = pattern is SurfacePattern recorded && recorded.Filter == Filter.Nearest ? SKFilterMode.Nearest : SKFilterMode.Linear;
			} else if (type == PatternType.Surface) {
				NativeMethods.cairo_pattern_get_surface(handle, out IntPtr surface);
				Format format = NativeMethods.cairo_image_surface_get_format(surface);
				if (format != Format.Argb32 && format != Format.Rgb24) throw new NotSupportedException("Recorded image pattern format: " + format);
				NativeMethods.cairo_surface_flush(surface);
				int width = NativeMethods.cairo_image_surface_get_width(surface), height = NativeMethods.cairo_image_surface_get_height(surface);
				int stride = NativeMethods.cairo_image_surface_get_stride(surface);
				using (var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, format == Format.Argb32 ? SKAlphaType.Premul : SKAlphaType.Opaque)) {
					var row = new byte[checked(width * 4)];
					IntPtr input = NativeMethods.cairo_image_surface_get_data(surface), output = bitmap.GetPixels();
					for (int y = 0; y < height; y++) { Marshal.Copy(IntPtr.Add(input, checked(y * stride)), row, 0, row.Length); Marshal.Copy(row, 0, IntPtr.Add(output, checked(y * bitmap.RowBytes)), row.Length); }
					image = SKImage.FromBitmap(bitmap);
				}
				if (usePixmanNearest)
					shader = CreatePixmanNearestShader(image, tile, pixmanScaleX, pixmanScaleY, pixmanTranslateX, pixmanTranslateY);
				shader ??= image.ToShader(tile, tile, new SKSamplingOptions(pattern is SurfacePattern sp && sp.Filter == Filter.Nearest ? SKFilterMode.Nearest : SKFilterMode.Linear));
			} else throw new NotSupportedException("Recorded source pattern: " + type);

			if (sourceSnapshot != null) { sourceTransform = inverse; Paint.Color = Color(1, 1, 1, alpha); return; }
			SKShader transformed = usePixmanNearest ? shader : shader.WithLocalMatrix(inverse);
			if (!ReferenceEquals(shader, transformed)) shader.Dispose();
			shader = transformed;
			Paint.Shader = shader; Paint.Color = Color(1, 1, 1, alpha);
		}

		internal void Draw(SKCanvas canvas, RecordedGpuBlur gpu = null, PointD deviceOffset = default, float outputScale = 1f)
		{
			DrawCore(canvas, gpu, deviceOffset, outputScale);
		}

		internal void SetTextCoverage(SKImage coverage, Operator op)
		{
			TextCoverage = coverage;
			if (coverage == null || Paint.Shader != null || sourceSnapshot != null) return;
			// Composite byte-rounded glyph coverage through the existing image
			// shader; Ganesh's runtime-blender text path can erase an Intel frame.
			Paint.BlendMode = Blend(op);
		}

		// A path filled or stroked with a solid colour or a gradient (including TextPath outlines, which carry pure
		// SKPath geometry with no glyph coverage shader). It replays on the Skia CPU raster without runtime effects,
		// glyphs, masks or image sampling.
		internal bool IsPlainVector => TextBlob == null && TextFont == null && TextCoverage == null &&
			image == null && nativeImage == null && sourceSnapshot == null && maskImage == null && maskPatternDrawing == null &&
			maskReplayPattern == null && !saturate && !usePixmanNearest;

		internal bool CanUseLcdCompositor => (TextBlob != null || TextFont != null) && Paint.Shader == null && !saturate &&
			sourceSnapshot == null && (Paint.BlendMode == SKBlendMode.SrcOver || Paint.BlendMode == SKBlendMode.Src || Paint.BlendMode == SKBlendMode.Screen ||
				TextCoverage != null && (Paint.BlendMode == SKBlendMode.Difference || Paint.BlendMode == SKBlendMode.Exclusion));

		internal bool TryGetTextCoverageBounds(int width, int height, PointD deviceOffset, out SKRectI bounds, out PointD coverageOriginInBounds)
		{
			if (TextCoverage == null) { bounds = default; coverageOriginInBounds = default; return false; }
			double targetLeft = TextCoverageOrigin.X + deviceOffset.X;
			double targetTop = TextCoverageOrigin.Y + deviceOffset.Y;
			int left = (int)Math.Clamp(Math.Floor(targetLeft), 0, width);
			int top = (int)Math.Clamp(Math.Floor(targetTop), 0, height);
			int right = (int)Math.Clamp(Math.Ceiling(targetLeft + TextCoverage.Width), 0, width);
			int bottom = (int)Math.Clamp(Math.Ceiling(targetTop + TextCoverage.Height), 0, height);
			if (right <= left || bottom <= top) { bounds = default; coverageOriginInBounds = default; return false; }
			bounds = new SKRectI(left, top, right, bottom);
			coverageOriginInBounds = new PointD(targetLeft - left, targetTop - top);
			return true;
		}

		internal bool Draw(SKSurface target, RecordedGpuBlur gpu, SKRuntimeEffect lcdEffect, int width, int height, PointD deviceOffset = default, bool transparentDestination = false)
		{
			if (target == null) throw new ArgumentNullException(nameof(target));
			// On GPU, keep native Skia glyph atlas rendering when no pre-captured coverage mask exists,
			// but composite pre-captured GDI/FreeType coverage so Windows GPU matches Cairo Win32 alpha
			// (green channel instead of Ganesh's max(R,G,B) LCD alpha, which creates dark fringes on transparent surfaces).
			if ((gpu != null && TextCoverage == null) || !CanUseLcdCompositor) { DrawCore(target.Canvas, gpu, deviceOffset); return false; }
			if (TextCoverage != null && gpu == null) {
				if (!TryGetTextCoverageBounds(width, height, deviceOffset, out SKRectI bounds, out PointD coverageOriginInBounds)) return true;
				if (transparentDestination && (Paint.BlendMode == SKBlendMode.SrcOver || Paint.BlendMode == SKBlendMode.Src)) {
					DrawDirectCoverageTransparent(GetOrCreateTransparentTextEffect(), TextCoverage, target.Canvas,
						Paint.ColorF.Alpha, Paint.Color, bounds.Width, bounds.Height, new PointD(bounds.Left, bounds.Top), coverageOriginInBounds);
					return true;
				}
				using var destination = target.Snapshot(bounds);
				if (destination == null) return true;

				DrawLcdComposite(lcdEffect ?? GetOrCreateLcdTextEffect(), TextCoverage, TextCoverage, destination, target.Canvas, Paint.BlendMode == SKBlendMode.Src,
					Paint.ColorF.Alpha, Paint.Color, bounds.Width, bounds.Height, new PointD(bounds.Left, bounds.Top), Paint.BlendMode == SKBlendMode.Screen, true, Paint.BlendMode, coverageOriginInBounds, Paint.ColorF);
			} else if (gpu != null) gpu.DrawLcdText(this, target, width, height, deviceOffset, transparentDestination);
			else DrawLcdTextCpu(target, lcdEffect ?? GetOrCreateLcdTextEffect(), width, height, deviceOffset);
			return true;
		}

		internal void DrawDirect(SKCanvas canvas, RecordedGpuBlur gpu = null, PointD deviceOffset = default) => DrawCore(canvas, gpu, deviceOffset);

		internal void DrawTextMask(SKCanvas canvas, PointD deviceOffset = default)
		{
			SKBlendMode operation = Paint.BlendMode;
			try {
				if (operation == SKBlendMode.Screen) Paint.BlendMode = SKBlendMode.SrcOver;
				DrawCore(canvas, null, deviceOffset);
			} finally { Paint.BlendMode = operation; }
		}

		void DrawCore(SKCanvas canvas, RecordedGpuBlur gpu, PointD deviceOffset = default, float outputScale = 1f, bool sourceOnly = false)
		{
			SKShader dependencyShader = null;
			SKImage dependencyImage = null;
			SKShader maskDependencyShader = null;
			SKImage maskDependencyImage = null;
			bool ownsDependencyImage = gpu == null;
			bool ownsMaskDependencyImage = gpu == null;
			if (sourceSnapshot != null) {
				if (gpu != null) dependencyImage = gpu.RenderSource(sourceSnapshot, out ownsDependencyImage);
				else {
					using var properties = new SKSurfaceProperties(SKPixelGeometry.RgbHorizontal);
					using var surface = SKSurface.Create(new SKImageInfo(sourceSnapshot.Width, sourceSnapshot.Height, SKColorType.Bgra8888, SKAlphaType.Premul), properties)
						?? throw new InvalidOperationException("Skia could not create a software GUI surface.");
					sourceSnapshot.DrawTo(surface); dependencyImage = surface.Snapshot();
				}
				dependencyShader = usePixmanNearest
					? CreatePixmanNearestShader(dependencyImage, sourceTile, pixmanScaleX, pixmanScaleY, pixmanTranslateX, pixmanTranslateY)
					: null;
				dependencyShader ??= dependencyImage.ToShader(sourceTile, sourceTile, new SKSamplingOptions(sourceFilter), sourceTransform);
				Paint.Shader = dependencyShader;
			}
			if (maskPatternDrawing?.sourceSnapshot != null) {
				if (gpu != null) maskDependencyImage = gpu.RenderSource(maskPatternDrawing.sourceSnapshot, out ownsMaskDependencyImage);
				else {
					using var properties = new SKSurfaceProperties(SKPixelGeometry.RgbHorizontal);
					using var surface = SKSurface.Create(new SKImageInfo(maskPatternDrawing.sourceSnapshot.Width, maskPatternDrawing.sourceSnapshot.Height, SKColorType.Bgra8888, SKAlphaType.Premul), properties)
						?? throw new InvalidOperationException("Skia could not create a software Cairo mask surface.");
					maskPatternDrawing.sourceSnapshot.DrawTo(surface); maskDependencyImage = surface.Snapshot();
				}
				maskDependencyShader = maskDependencyImage.ToShader(maskPatternDrawing.sourceTile, maskPatternDrawing.sourceTile,
					new SKSamplingOptions(maskPatternDrawing.sourceFilter), maskPatternDrawing.sourceTransform);
			}
			int save = canvas.Save();
			try {
				canvas.ResetMatrix();
				canvas.Scale (outputScale);
				canvas.Translate ((float)deviceOffset.X, (float)deviceOffset.Y);
				if (!sourceOnly) foreach (RecordedGuiClip clip in Clips) canvas.ClipPath(clip.Path, SKClipOperation.Intersect, clip.Antialias);
				if (TextInkClip.HasValue) canvas.ClipRect(TextInkClip.Value, SKClipOperation.Intersect, false);
				SKMatrix drawMatrix = new SKMatrix (
					Matrix.ScaleX * outputScale, Matrix.SkewX * outputScale, (Matrix.TransX + (float)deviceOffset.X) * outputScale,
					Matrix.SkewY * outputScale, Matrix.ScaleY * outputScale, (Matrix.TransY + (float)deviceOffset.Y) * outputScale,
					0, 0, 1);
				if (!Paint.IsAntialias) {
					// Cairo assigns exact pixel-center ties to the upper/left sample.
					// Bias aliased Skia edges by a tiny device-space amount to preserve
					// that ownership without moving visible non-tie edges by a pixel.
					drawMatrix.TransX -= 1f / 1024f;
					drawMatrix.TransY -= 1f / 1024f;
				}
				canvas.SetMatrix(drawMatrix);
				// Cairo's IN, OUT, DEST_IN and DEST_ATOP are not bounded by the mask: they also rewrite the clipped area outside
				// the shape, where the source is transparent. Composite the shape as a layer so the operator sees that whole area.
				SKBlendMode operation = Paint.BlendMode;
				bool unbounded = !PaintAll && (operation == SKBlendMode.SrcIn || operation == SKBlendMode.SrcOut || operation == SKBlendMode.DstIn || operation == SKBlendMode.DstATop);
				bool layered = !sourceOnly && (unbounded || maskImage != null || maskPatternDrawing != null);
				if (layered) {
				using var layerPaint = new SKPaint { BlendMode = operation };
				if (saturate) layerPaint.Blender = RecordedCairoSaturate.Blender;
				canvas.SaveLayer(layerPaint);
				Paint.BlendMode = SKBlendMode.SrcOver;
				}
				try {
				if (sourceOnly) canvas.DrawPaint(Paint);
				else if (TextBlob != null) canvas.DrawText(TextBlob, TextX, TextY, Paint);
				else if (TextFont != null) {
					if (IntPtr.Size == 4) DrawRecordedText(canvas, Text, TextX, TextY, TextFont, Paint);
					else canvas.DrawText(Text, TextX, TextY, TextFont, Paint);
				}
				else if (PaintAll) canvas.DrawPaint(Paint);
				else if (!(gpu != null && IsTextPath && Paint.IsAntialias && Paint.Shader == null && sourceSnapshot == null &&
					maskImage == null && maskPatternDrawing == null && !saturate && Paint.BlendMode == SKBlendMode.SrcOver &&
					TryDrawAnalyticTextPath(canvas, drawMatrix)))
					canvas.DrawPath(Path, Paint);
				if (!sourceOnly && (maskImage != null || maskPatternDrawing != null)) {
					using var maskShader = maskImage?.ToShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal,
						new SKSamplingOptions(SKFilterMode.Linear));
					using var maskPaint = new SKPaint {
						BlendMode = SKBlendMode.DstIn, IsAntialias = false,
						Color = maskPatternDrawing?.Paint.Color ?? SKColors.White,
						Shader = maskShader ?? maskDependencyShader ?? maskPatternDrawing?.Paint.Shader
					};
					canvas.Save();
					if (maskImage != null) canvas.Translate(maskX, maskY);
					canvas.DrawPaint(maskPaint);
					canvas.Restore();
				}
				} finally { if (layered) { Paint.BlendMode = operation; if (saturate) Paint.Blender = RecordedCairoSaturate.Blender; canvas.Restore(); } }
			} finally {
				canvas.RestoreToCount(save);
				if (dependencyShader != null) { Paint.Shader = null; dependencyShader.Dispose(); }
				if (maskDependencyShader != null) maskDependencyShader.Dispose();
				if (ownsDependencyImage) dependencyImage?.Dispose();
				if (ownsMaskDependencyImage) maskDependencyImage?.Dispose();
			}
		}

		// Ganesh tessellates small curved text outlines (such as stroked inventory stack numbers
		// and outlined HUD counters) with coarser coverage than Cairo's analytic scan converter.
		// Rasterizing ink-cropped TextPath geometry on CPU uses Skia's 256-level analytic AA.
		bool TryDrawAnalyticTextPath(SKCanvas canvas, SKMatrix drawMatrix)
		{
			if (Path == null) return false;
			SKRect pathBounds = Path.Bounds;
			if (pathBounds.IsEmpty) return false;
			if (Paint.Style == SKPaintStyle.Stroke) {
				float pad = MathF.Max(Paint.StrokeWidth * 0.5f, 1f) * MathF.Max(Paint.StrokeMiter, 1f);
				pathBounds.Inflate(pad, pad);
			}
			SKRect devBounds = drawMatrix.MapRect(pathBounds);
			if (!float.IsFinite(devBounds.Left) || !float.IsFinite(devBounds.Top) ||
				!float.IsFinite(devBounds.Right) || !float.IsFinite(devBounds.Bottom))
				return false;
			SKRectI clipBounds = canvas.DeviceClipBounds;
			if (clipBounds.IsEmpty) return true;
			int left = Math.Max(clipBounds.Left, (int)MathF.Floor(devBounds.Left) - 2);
			int top = Math.Max(clipBounds.Top, (int)MathF.Floor(devBounds.Top) - 2);
			int right = Math.Min(clipBounds.Right, (int)MathF.Ceiling(devBounds.Right) + 2);
			int bottom = Math.Min(clipBounds.Bottom, (int)MathF.Ceiling(devBounds.Bottom) + 2);
			int bw = right - left, bh = bottom - top;
			if (bw <= 0 || bh <= 0) return true;
			if ((long)bw * bh > 512L * 128L) return false;

			using var raster = SKSurface.Create(new SKImageInfo(bw, bh, SKColorType.Rgba8888, SKAlphaType.Premul));
			if (raster == null) return false;
			SKCanvas rasterCanvas = raster.Canvas;
			rasterCanvas.Clear(SKColors.Transparent);
			rasterCanvas.SetMatrix(new SKMatrix(
				drawMatrix.ScaleX, drawMatrix.SkewX, drawMatrix.TransX - left,
				drawMatrix.SkewY, drawMatrix.ScaleY, drawMatrix.TransY - top,
				0, 0, 1));
			rasterCanvas.DrawPath(Path, Paint);
			using SKImage image = raster.Snapshot();
			if (image == null) return false;

			int save = canvas.Save();
			try {
				canvas.ResetMatrix();
				using var blitPaint = new SKPaint { BlendMode = SKBlendMode.SrcOver, IsAntialias = false };
				canvas.DrawImage(image, left, top, new SKSamplingOptions(SKFilterMode.Nearest), blitPaint);
			} finally { canvas.RestoreToCount(save); }
			return true;
		}

		// Keep text submission outside the large replay method. On Windows x86,
		// calling DrawText here lost fractional positioning despite the font's
		// Subpixel flag; a non-inlined helper preserved the recorded origin.
		[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
		static void DrawRecordedText(SKCanvas canvas, string text, float x, float y, SKFont font, SKPaint paint)
		{
			canvas.DrawText(text, x, y, font, paint);
		}

		internal void DrawLcdTextCpu(SKSurface target, SKRuntimeEffect effect, int width, int height, PointD deviceOffset = default)
		{
			if (effect == null) throw new ArgumentNullException(nameof(effect));
			if (!TryGetLcdTextBounds(width, height, deviceOffset, out SKRectI bounds)) return;
			int rasterWidth = bounds.Width, rasterHeight = bounds.Height;
			// LCD masks need Skia's native N32 format and an opaque surface. These
			// black/white rasters are coverage inputs only; the final GUI surface
			// keeps its own alpha type and is composited below.
			var info = new SKImageInfo(rasterWidth, rasterHeight, SKColorType.Bgra8888, SKAlphaType.Opaque);
			using var properties = new SKSurfaceProperties(SKPixelGeometry.RgbHorizontal);
			using var black = SKSurface.Create(info, properties) ?? throw new InvalidOperationException("Skia could not create a CPU LCD black surface.");
			using var white = SKSurface.Create(info, properties) ?? throw new InvalidOperationException("Skia could not create a CPU LCD white surface.");
			black.Canvas.Clear(SKColors.Black); white.Canvas.Clear(SKColors.White);
			var rasterOffset = new PointD(deviceOffset.X - bounds.Left, deviceOffset.Y - bounds.Top);
			DrawTextMask(black.Canvas, rasterOffset); DrawTextMask(white.Canvas, rasterOffset);
			using SKImage blackImage = black.Snapshot();
			using SKImage whiteImage = white.Snapshot();
			using SKImage destination = target.Snapshot(bounds)
				?? throw new InvalidOperationException("Skia could not snapshot the destination under LCD text.");
			DrawLcdComposite(effect, blackImage, whiteImage, destination, target.Canvas, Paint.BlendMode == SKBlendMode.Src,
				Paint.ColorF.Alpha, Paint.Color, rasterWidth, rasterHeight,
				new PointD(bounds.Left, bounds.Top), Paint.BlendMode == SKBlendMode.Screen);
		}

		bool TryGetLcdTextBounds(int width, int height, PointD deviceOffset, out SKRectI bounds)
		{
			bounds = default;
			if (width <= 0 || height <= 0) return false;

			SKRect textBounds;
			if (TextBlob != null) {
				textBounds = TextBlob.Bounds;
				textBounds = new SKRect(textBounds.Left + TextX, textBounds.Top + TextY,
					textBounds.Right + TextX, textBounds.Bottom + TextY);
			} else if (TextFont != null && !string.IsNullOrEmpty(Text)) {
				TextFont.MeasureText(Text, out textBounds, Paint);
				textBounds = new SKRect(textBounds.Left + TextX, textBounds.Top + TextY,
					textBounds.Right + TextX, textBounds.Bottom + TextY);
			} else {
				return false;
			}

			if (textBounds.Right <= textBounds.Left || textBounds.Bottom <= textBounds.Top) return false;
			textBounds = Matrix.MapRect(textBounds);
			textBounds = new SKRect(
				textBounds.Left + (float)deviceOffset.X,
				textBounds.Top + (float)deviceOffset.Y,
				textBounds.Right + (float)deviceOffset.X,
				textBounds.Bottom + (float)deviceOffset.Y);

			if (!float.IsFinite(textBounds.Left) || !float.IsFinite(textBounds.Top) ||
				!float.IsFinite(textBounds.Right) || !float.IsFinite(textBounds.Bottom)) {
				bounds = new SKRectI(0, 0, width, height);
				return true;
			}

			// Keep a small device-space fringe for LCD coverage after the recorded
			// transform, while avoiding full-surface clears and composites for long
			// rich-text images such as the credits screen.
			const double lcdFringe = 2;
			int left = (int)Math.Clamp(Math.Floor(textBounds.Left) - lcdFringe, 0, width);
			int top = (int)Math.Clamp(Math.Floor(textBounds.Top) - lcdFringe, 0, height);
			int right = (int)Math.Clamp(Math.Ceiling(textBounds.Right) + lcdFringe, 0, width);
			int bottom = (int)Math.Clamp(Math.Ceiling(textBounds.Bottom) + lcdFringe, 0, height);
			if (right <= left || bottom <= top) return false;

			bounds = new SKRectI(left, top, right, bottom);
			return true;
		}

		internal static void DrawLcdComposite(SKRuntimeEffect effect, SKImage black, SKImage white, SKImage destination,
			SKCanvas canvas, bool sourceOperator, float sourceAlpha, SKColor sourceColor, int width, int height, PointD deviceOffset = default, bool screenOperator = false, bool directCoverage = false, SKBlendMode separableMode = SKBlendMode.SrcOver, PointD coverageOrigin = default, SKColorF directSource = default)
		{
			// Pixman receives Cairo's solid source as the high byte of 16-bit premultiplied channels.
			float Premultiplied(float channel) => MathF.Floor(channel * directSource.Alpha * 255f + .5f);
			bool invertGamma = Environment.GetEnvironmentVariable("OPTIMUM_GUI_LCD_GAMMA_INVERSE") switch {
				"0" => false,
				"1" => true,
				// Cairo's Win32 LCD output uses GDI's gamma-correct coverage blend;
				// the same inverse-gamma pass used for the Linux Pixman reference is
				// needed to match it on Windows. Keep the environment override for
				// driver-specific diagnostics and preserve the other platforms.
				_ => OperatingSystem.IsLinux() || OperatingSystem.IsWindows()
			};
			var uniforms = new SKRuntimeEffectUniforms(effect) {
				["sourceOperator"] = sourceOperator ? 1 : 0,
				["screenOperator"] = screenOperator ? 1 : 0,
				["separableOperator"] = separableMode == SKBlendMode.Difference ? 1 : separableMode == SKBlendMode.Exclusion ? 2 : 0,
				["directCoverage"] = directCoverage ? 1 : 0,
				["textCoverageOrigin"] = new float[] { (float)coverageOrigin.X, (float)coverageOrigin.Y },
				["sourceAlpha"] = sourceAlpha,
				["directSource"] = new float[] { Premultiplied(directSource.Red), Premultiplied(directSource.Green), Premultiplied(directSource.Blue), MathF.Floor(directSource.Alpha * 255f + .5f) },
				["invertGamma"] = invertGamma ? 1 : 0,
				["sourceColor"] = new float[] { sourceColor.Red / 255f, sourceColor.Green / 255f, sourceColor.Blue / 255f },
				["colorIndices"] = new int[] { sourceColor.Red >> 5, sourceColor.Green >> 5, sourceColor.Blue >> 5 }
			};
			var coverageTile = directCoverage ? SKShaderTileMode.Decal : SKShaderTileMode.Clamp;
			using var blackShader = black.ToShader(coverageTile, coverageTile, new SKSamplingOptions(SKFilterMode.Nearest));
			using var whiteShader = white.ToShader(coverageTile, coverageTile, new SKSamplingOptions(SKFilterMode.Nearest));
			using var destinationShader = destination.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, new SKSamplingOptions(SKFilterMode.Nearest));
			SKImage inverseGammaTable = gammaInverseTable ??= CreateGammaInverseTable();
			using var inverseGammaShader = inverseGammaTable.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, new SKSamplingOptions(SKFilterMode.Nearest));
			var children = new SKRuntimeEffectChildren(effect) {
				["blackImage"] = blackShader,
				["whiteImage"] = whiteShader,
				["destinationImage"] = destinationShader,
				["inverseGammaTable"] = inverseGammaShader
			};
			using var shader = effect.ToShader(uniforms, children);
			using var paint = new SKPaint { Shader = shader, BlendMode = SKBlendMode.Src, IsAntialias = false };
			if (shader == null) throw new InvalidOperationException("Skia rejected the LCD text compositor shader.");
			int save = canvas.Save();
			try { canvas.ResetMatrix(); canvas.Translate ((float)deviceOffset.X, (float)deviceOffset.Y); canvas.DrawRect(0, 0, width, height, paint); }
			finally { canvas.RestoreToCount(save); }
		}

		private static readonly object textEffectSync = new object();
		private static SKRuntimeEffect staticLcdTextEffect;
		private static SKRuntimeEffect staticTransparentTextEffect;

		internal static SKRuntimeEffect GetOrCreateLcdTextEffect()
		{
			if (staticLcdTextEffect != null) return staticLcdTextEffect;
			lock (textEffectSync)
			{
				if (staticLcdTextEffect != null) return staticLcdTextEffect;
				var effect = SKRuntimeEffect.CreateShader(LcdTextCompositorShaderSource, out string errors);
				if (effect == null) throw new NotSupportedException("Recorded LCD text compositor shader compilation failed: " + errors);
				return staticLcdTextEffect = effect;
			}
		}

		internal static SKRuntimeEffect GetOrCreateTransparentTextEffect()
		{
			if (staticTransparentTextEffect != null) return staticTransparentTextEffect;
			lock (textEffectSync)
			{
				if (staticTransparentTextEffect != null) return staticTransparentTextEffect;
				var effect = SKRuntimeEffect.CreateShader(DirectTextCoverageTransparentShaderSource, out string errors);
				if (effect == null) throw new NotSupportedException("Recorded direct text coverage shader compilation failed: " + errors);
				return staticTransparentTextEffect = effect;
			}
		}

		internal static void DrawDirectCoverageTransparent(SKRuntimeEffect effect, SKImage coverage, SKCanvas canvas,
			float sourceAlpha, SKColor sourceColor, int width, int height, PointD deviceOffset, PointD coverageOrigin)
		{
			var uniforms = new SKRuntimeEffectUniforms(effect) {
				["textCoverageOrigin"] = new float[] { (float)coverageOrigin.X, (float)coverageOrigin.Y },
				["sourceAlpha"] = sourceAlpha,
				["sourceColor"] = new float[] { sourceColor.Red / 255f, sourceColor.Green / 255f, sourceColor.Blue / 255f }
			};
			using var coverageShader = coverage.ToShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal, new SKSamplingOptions(SKFilterMode.Nearest));
			var children = new SKRuntimeEffectChildren(effect) {
				["blackImage"] = coverageShader
			};
			using var shader = effect.ToShader(uniforms, children);
			if (shader == null) throw new InvalidOperationException("Skia rejected the direct text coverage shader.");
			using var paint = new SKPaint { Shader = shader, BlendMode = SKBlendMode.Src, IsAntialias = false };
			int save = canvas.Save();
			try { canvas.ResetMatrix(); canvas.Translate((float)deviceOffset.X, (float)deviceOffset.Y); canvas.DrawRect(0, 0, width, height, paint); }
			finally { canvas.RestoreToCount(save); }
		}

		internal static string DirectTextCoverageTransparentShaderSource => @"
uniform shader blackImage;
uniform float2 textCoverageOrigin;
uniform float sourceAlpha;
uniform float3 sourceColor;
half4 main(float2 p) {
    float3 cov = blackImage.eval(p - textCoverageOrigin).rgb;
    return half4(sourceColor * sourceAlpha * cov, sourceAlpha * cov.g);
}";

		internal static string LcdTextCompositorShaderSource => @"
uniform shader blackImage;
uniform shader whiteImage;
uniform shader destinationImage;
uniform shader inverseGammaTable;
uniform int sourceOperator;
uniform int screenOperator;
uniform int separableOperator;
uniform int directCoverage;
uniform float2 textCoverageOrigin;
uniform float sourceAlpha;
uniform float4 directSource;
uniform int invertGamma;
uniform float3 sourceColor;
uniform int3 colorIndices;
float3 DivOne(float3 x) { return floor((x + 128.0 + floor((x + 128.0) / 256.0)) / 256.0); }
half4 main(float2 p) {
    float2 coveragePoint = directCoverage != 0 ? p - textCoverageOrigin : p;
    float4 black = blackImage.eval(coveragePoint);
    float4 white = whiteImage.eval(coveragePoint);
    float4 destination = destinationImage.eval(p);
    if (directCoverage != 0) {
        float3 source = sourceColor * sourceAlpha * black.rgb;
        float alpha = sourceAlpha * black.g;
				if (sourceOperator != 0) {
					return half4(source + destination.rgb * (1.0 - black.rgb), alpha + destination.a * (1.0 - black.g));
				}
        if (separableOperator != 0 || screenOperator != 0) {
            // Pixman 0.46 combine_<mode>_ca/_u: byte-rounded source IN mask, one final DIV_ONE_UN8.
            float3 m = floor(black.rgb * 255.0 + 0.5);
            float4 d = floor(destination * 255.0 + 0.5);
            float3 s = DivOne(directSource.rgb * m);
            float3 a = DivOne(directSource.a * m);
            float3 blend = separableOperator == 1 ? abs(s * d.a - d.rgb * a)
                : separableOperator == 2 ? s * d.a + d.rgb * a - 2.0 * d.rgb * s
                : s * d.a + d.rgb * a - s * d.rgb;
            float3 rgb = clamp((255.0 - a) * d.rgb + (255.0 - d.a) * s + blend, 0.0, 65025.0);
            float resultAlpha = clamp(d.a * 255.0 + a.g * 255.0 - a.g * d.a, 0.0, 65025.0);
            return half4(float4(DivOne(rgb), DivOne(float3(resultAlpha)).x) / 255.0);
        }
        return half4(source + destination.rgb * (screenOperator != 0 ? 1.0 - source : 1.0 - sourceAlpha * black.rgb),
            alpha + destination.a * (1.0 - alpha));
    }
    float3 retention = clamp(white.rgb - black.rgb, 0.0, 1.0);
    if (invertGamma != 0) {
        float3 coverage = clamp(1.0 - retention, 0.0, 1.0);
        if (sourceOperator == 0) coverage = clamp(coverage / max(sourceAlpha, 1.0 / 255.0), 0.0, 1.0);
        float3 rawCoverage = float3(
            inverseGammaTable.eval(float2(coverage.r * 255.0 + 0.5, float(colorIndices.r) + 0.5)).r,
            inverseGammaTable.eval(float2(coverage.g * 255.0 + 0.5, float(colorIndices.g) + 0.5)).r,
            inverseGammaTable.eval(float2(coverage.b * 255.0 + 0.5, float(colorIndices.b) + 0.5)).r);
        float3 sourcePremul = sourceColor * sourceAlpha;
        float3 destinationRetention = sourceOperator != 0 ? 1.0 - rawCoverage : 1.0 - sourceAlpha * rawCoverage;
        float3 rgb = sourcePremul * rawCoverage + destination.rgb * (screenOperator != 0 ? 1.0 - sourcePremul * rawCoverage : destinationRetention);
        float alpha = sourceAlpha * rawCoverage.g + destination.a * destinationRetention.g;
        return half4(rgb, alpha);
    }
    float3 rgb = black.rgb + (screenOperator != 0 ? 1.0 - black.rgb : retention) * destination.rgb;
    float alpha = sourceOperator != 0
        ? sourceAlpha * (1.0 - retention.g) + destination.a * retention.g
        : (1.0 - retention.g) + destination.a * retention.g;
    return half4(rgb, alpha);
}";

		static SKImage CreateGammaInverseTable()
		{
			// Skia's LCD mask preblend uses canonical 3-bit source channels, an sRGB
			// transfer curve and 128/255 contrast for the null-color-space software
			// surface used by this recorder. The table reverses that quantized mapping
			// by choosing the midpoint of the nearest raw-coverage interval.
			using var bitmap = new SKBitmap(256, 8, SKColorType.Rgba8888, SKAlphaType.Opaque);
			for (int colorIndex = 0; colorIndex < 8; colorIndex++) {
				int canonicalByte = (colorIndex << 5) | (colorIndex << 2) | (colorIndex >> 1);
				float source = canonicalByte / 255f;
				float destination = 1f - source;
				float linearSource = SrgbToLinear(source);
				float linearDestination = SrgbToLinear(destination);
				float adjustedContrast = (128f / 255f) * linearDestination;
				var forward = new float[256];
				for (int raw = 0; raw < 256; raw++) {
					float alpha = raw / 255f;
					float contrastedAlpha = alpha + (1f - alpha) * adjustedContrast * alpha;
					float linearOutput = linearSource * contrastedAlpha + linearDestination * (1f - contrastedAlpha);
					float output = LinearToSrgb(linearOutput);
					float result = (output - destination) / (source - destination);
					int gammaByte = Math.Clamp((int)MathF.Floor(result * 255f + 0.5f), 0, 255);
					forward[raw] = (gammaByte >> 2) * (255f / 63f);
				}
				for (int observed = 0; observed < 256; observed++) {
					float best = float.MaxValue;
					int first = 0, last = 0;
					for (int raw = 0; raw < 256; raw++) {
						float error = MathF.Abs(forward[raw] - observed);
						if (error < best) { best = error; first = last = raw; }
						else if (error == best) last = raw;
					}
					int inverse = observed == 0 ? 0 : observed == 255 ? 255 : (first + last) / 2;
					bitmap.SetPixel(observed, colorIndex, new SKColor((byte)inverse, 0, 0, 255));
				}
			}
			return SKImage.FromBitmap(bitmap);
		}

		static float SrgbToLinear(float value) => value <= 0.04045f ? value / 12.92f : MathF.Pow((value + 0.055f) / 1.055f, 2.4f);
		static float LinearToSrgb(float value) => value <= 0.0031308f ? value * 12.92f : 1.055f * MathF.Pow(value, 1f / 2.4f) - 0.055f;

		internal static SKMatrix ToSkia(Matrix matrix) => new SKMatrix((float)matrix.Xx, (float)matrix.Xy, (float)matrix.X0, (float)matrix.Yx, (float)matrix.Yy, (float)matrix.Y0, 0, 0, 1);
		static SKColorF SolidColor(double r, double g, double b, double a)
		{
			byte alpha = PremultipliedByte(a);
			if (alpha == 0) return new SKColorF(0, 0, 0, 0);
			return new SKColorF(PremultipliedByte(r * a) / (float)alpha,
				PremultipliedByte(g * a) / (float)alpha,
				PremultipliedByte(b * a) / (float)alpha, alpha / 255f);
		}
		static byte PremultipliedByte(double value) => (byte)((int)(Math.Max(0, Math.Min(1, value)) * 65535 + .5) >> 8);

		internal static SKColor Color(double r, double g, double b, double a) => new SKColor(Byte(r), Byte(g), Byte(b), Byte(a));
		static byte Byte(double value) => (byte)Math.Round(Math.Max(0, Math.Min(1, value)) * 255, MidpointRounding.AwayFromZero);
		static SKShaderTileMode Tile(Extend value) => value == Extend.Repeat ? SKShaderTileMode.Repeat : value == Extend.Reflect ? SKShaderTileMode.Mirror : value == Extend.Pad ? SKShaderTileMode.Clamp : SKShaderTileMode.Decal;
		static SKBlendMode Blend(Operator value) => value switch {
			Operator.Clear => SKBlendMode.Clear, Operator.Source => SKBlendMode.Src, Operator.Over => SKBlendMode.SrcOver,
			Operator.In => SKBlendMode.SrcIn, Operator.Out => SKBlendMode.SrcOut, Operator.Atop => SKBlendMode.SrcATop,
			Operator.Dest => SKBlendMode.Dst, Operator.DestOver => SKBlendMode.DstOver, Operator.DestIn => SKBlendMode.DstIn,
			Operator.DestOut => SKBlendMode.DstOut, Operator.DestAtop => SKBlendMode.DstATop, Operator.Xor => SKBlendMode.Xor,
			Operator.Add => SKBlendMode.Plus, Operator.Multiply => SKBlendMode.Multiply, Operator.Screen => SKBlendMode.Screen,
			Operator.Overlay => SKBlendMode.Overlay, Operator.Darken => SKBlendMode.Darken, Operator.Lighten => SKBlendMode.Lighten,
			Operator.ColorDodge => SKBlendMode.ColorDodge, Operator.ColorBurn => SKBlendMode.ColorBurn,
			Operator.HardLight => SKBlendMode.HardLight, Operator.SoftLight => SKBlendMode.SoftLight,
			Operator.Difference => SKBlendMode.Difference, Operator.Exclusion => SKBlendMode.Exclusion,
			Operator.HSL_Hue => SKBlendMode.Hue, Operator.HSL_Saturation => SKBlendMode.Saturation,
			Operator.HSL_Color => SKBlendMode.Color, Operator.HSL_Luminosity => SKBlendMode.Luminosity,
			Operator.Saturate => SKBlendMode.SrcOver,
			_ => throw new NotSupportedException("Cairo operator has no Skia equivalent: " + value)
		};

		[StructLayout(LayoutKind.Sequential)] struct NativePath { internal Status Status; internal IntPtr Data; internal int Count; }
		static SKPath CopyFlatPath(ManagedGraphicsState state)
		{
			using var profile = SurfaceRecordingDiagnostics.Profile(SurfaceRecordingDiagnostics.ProfileStage.PathCopy);
			return state.CopySkiaPath(flatten: true);
		}

		internal static SKPath CopyPath(ManagedGraphicsState state)
		{
			using var profile = SurfaceRecordingDiagnostics.Profile(SurfaceRecordingDiagnostics.ProfileStage.PathCopy);
			return state.CopySkiaPath(flatten: false);
		}
		internal static SKPath CopyPath(Context context)
		{
		using var profile = SurfaceRecordingDiagnostics.Profile(SurfaceRecordingDiagnostics.ProfileStage.PathCopy);
		using (Path native = context.CopyPath()) return CopyPath(native.Handle);
		}
		internal static SKPath CopyPath(ManagedGraphicsState.PathElement[] elements)
		{
		RecordedPreparationCache.Key key = null;
		int dataCount = 0;
		foreach (var element in elements) dataCount += element.Op == ManagedGraphicsState.PathOp.ClosePath ? 1 : element.Op == ManagedGraphicsState.PathOp.CurveTo ? 4 : 2;
		if (RecordedPreparationCache.Enabled && dataCount <= 4096) {
		// Same key layout as the native path data so both conversions share cache entries.
		var words = new long[dataCount * 2];
		int index = 0;
		foreach (var element in elements) {
		int length = element.Op == ManagedGraphicsState.PathOp.ClosePath ? 1 : element.Op == ManagedGraphicsState.PathOp.CurveTo ? 4 : 2;
		words[index * 2] = (int)element.Op; words[index * 2 + 1] = length;
		if (length >= 2) { words[(index + 1) * 2] = BitConverter.DoubleToInt64Bits(element.X1); words[(index + 1) * 2 + 1] = BitConverter.DoubleToInt64Bits(element.Y1); }
		if (length >= 4) {
		words[(index + 2) * 2] = BitConverter.DoubleToInt64Bits(element.X2); words[(index + 2) * 2 + 1] = BitConverter.DoubleToInt64Bits(element.Y2);
		words[(index + 3) * 2] = BitConverter.DoubleToInt64Bits(element.X3); words[(index + 3) * 2 + 1] = BitConverter.DoubleToInt64Bits(element.Y3);
		}
		index += length;
		}
		key = new RecordedPreparationCache.Key(3, words);
		using (var cached = RecordedPreparationCache.Acquire<RecordedPreparationCache.Geometry>(key)) if (cached != null) return new SKPath(cached.Path);
		}
		using var conversion = SurfaceRecordingDiagnostics.Profile(SurfaceRecordingDiagnostics.ProfileStage.PathConversion);
		var result = new SKPath();
		try {
		foreach (var element in elements) {
		switch (element.Op) {
		case ManagedGraphicsState.PathOp.MoveTo: result.MoveTo((float)element.X1, (float)element.Y1); break;
		case ManagedGraphicsState.PathOp.LineTo: result.LineTo((float)element.X1, (float)element.Y1); break;
		case ManagedGraphicsState.PathOp.CurveTo: result.CubicTo((float)element.X1, (float)element.Y1, (float)element.X2, (float)element.Y2, (float)element.X3, (float)element.Y3); break;
		default: result.Close(); break;
		}
		}
		if (key != null) using (var prepared = new RecordedPreparationCache.Geometry(new SKPath(result))) RecordedPreparationCache.Store(key, prepared);
		return result;
		} catch { result.Dispose(); throw; }
		}
		internal static SKPath CopyPath(IntPtr handle)
		{
			NativePath data = Marshal.PtrToStructure<NativePath>(handle);
			if (data.Status != Status.Success) throw new InvalidOperationException("Cairo path capture: " + data.Status);
			RecordedPreparationCache.Key key = null;
			if (RecordedPreparationCache.Enabled && data.Count >= 0 && data.Count <= 4096) {
				// Normalize only initialized union fields. Native header padding is not a key.
				var words = new long[data.Count * 2];
				for (int index = 0; index < data.Count;) {
					IntPtr p = IntPtr.Add(data.Data, index * 16); int kind = Marshal.ReadInt32(p), length = Marshal.ReadInt32(p, 4);
					int expected = kind == 0 || kind == 1 ? 2 : kind == 2 ? 4 : kind == 3 ? 1 : 0;
					if (expected == 0 || length != expected || index + length > data.Count) throw new InvalidOperationException("Malformed Cairo path.");
					words[index * 2] = kind; words[index * 2 + 1] = length;
					for (int i = 1; i < length; i++) { words[(index+i)*2] = Marshal.ReadInt64(p, i*16); words[(index+i)*2+1] = Marshal.ReadInt64(p, i*16+8); }
					index += length;
				}
				key = new RecordedPreparationCache.Key(3, words);
				using (var cached = RecordedPreparationCache.Acquire<RecordedPreparationCache.Geometry>(key)) if (cached != null) return new SKPath(cached.Path);
			}
			using var profile = SurfaceRecordingDiagnostics.Profile(SurfaceRecordingDiagnostics.ProfileStage.PathConversion);
			var result = new SKPath();
			try {
				for (int index = 0; index < data.Count;) {
					IntPtr p = IntPtr.Add(data.Data, checked(index * 16)); int kind = Marshal.ReadInt32(p), length = Marshal.ReadInt32(p, 4);
					if (length <= 0 || index + length > data.Count) throw new InvalidOperationException("Malformed Cairo path.");
					if (kind == 0) result.MoveTo(Point(p, 1));
					else if (kind == 1) result.LineTo(Point(p, 1));
					else if (kind == 2) result.CubicTo(Point(p, 1), Point(p, 2), Point(p, 3));
					else if (kind == 3) result.Close();
					else throw new InvalidOperationException("Unknown Cairo path command.");
					index += length;
				}
				if (key != null) using (var prepared = new RecordedPreparationCache.Geometry(new SKPath(result))) RecordedPreparationCache.Store(key, prepared);
				return result;
			} catch { result.Dispose(); throw; }
		}
		static SKPoint Point(IntPtr data, int index) => new SKPoint((float)BitConverter.Int64BitsToDouble(Marshal.ReadInt64(data, index * 16)), (float)BitConverter.Int64BitsToDouble(Marshal.ReadInt64(data, index * 16 + 8)));
		public void Dispose() { Path?.Dispose(); TextCoverage?.Dispose(); TextFont?.Dispose(); TextBlob?.Dispose(); dash?.Dispose(); Paint?.Dispose(); shader?.Dispose(); image?.Dispose(); maskImage?.Dispose(); maskPatternDrawing?.Dispose(); maskReplayPattern?.Dispose(); nativeSource?.Dispose(); nativeImage?.Dispose(); sourceSnapshot?.Dispose(); }

		static SKImage CaptureMask(ImageSurface surface)
		{
			if (surface == null) throw new ArgumentNullException(nameof(surface));
			int width = surface.Width, height = surface.Height;
			Format format = surface.Format;
			int stride = surface.Stride;
			byte[] data = surface.Data;
			if (data == null) throw new InvalidOperationException("Cairo mask surface has no readable pixel data.");
			var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
			using var bitmap = new SKBitmap(info);
			IntPtr pixels = bitmap.GetPixels();
			if (pixels == IntPtr.Zero) throw new InvalidOperationException("Skia could not allocate a Cairo mask snapshot.");
			byte[] row = new byte[checked(width * 4)];
			for (int y = 0; y < height; y++) {
				Array.Clear(row, 0, row.Length);
				int source = checked(y * stride);
				switch (format) {
				case Format.Argb32:
				case Format.Rgb24:
					Buffer.BlockCopy(data, source, row, 0, Math.Min(row.Length, stride));
					if (format == Format.Rgb24) for (int x = 0; x < width; x++) row[x * 4 + 3] = 255;
					break;
				case Format.A8:
					for (int x = 0; x < width; x++) row[x * 4 + 3] = data[source + x];
					break;
				case Format.A1:
					for (int x = 0; x < width; x++) {
						int bit = BitConverter.IsLittleEndian ? x & 7 : 7 - (x & 7);
						row[x * 4 + 3] = (data[source + (x >> 3)] & (1 << bit)) != 0 ? (byte)255 : (byte)0;
					}
					break;
				case Format.Rgb16565:
					for (int x = 0; x < width; x++) row[x * 4 + 3] = 255;
					break;
				default: throw new NotSupportedException("Managed Cairo masks require ARGB32, RGB24, A8, A1, or RGB565 image surfaces.");
				}
				Marshal.Copy(row, 0, IntPtr.Add(pixels, y * bitmap.RowBytes), row.Length);
			}
			return SKImage.FromBitmap(bitmap);
		}
	}

	internal sealed class RecordedGuiClip : IDisposable
	{
		internal readonly SKPath Path;
		internal readonly bool Antialias;
		internal RecordedGuiClip(ManagedGraphicsState context) { Path = RecordedGuiDrawing.CopyPath(context); Path.FillType = context.FillRule == FillRule.EvenOdd ? SKPathFillType.EvenOdd : SKPathFillType.Winding; Path.Transform(RecordedGuiDrawing.ToSkia(context.Matrix)); Antialias = context.Antialias != Cairo.Antialias.None;
			// Aliased clips follow the same pixel-centre tie ownership as aliased fills (see RecordedGuiDrawing.DrawCore).
			if (!Antialias) Path.Transform(SKMatrix.CreateTranslation(-1f / 1024f, -1f / 1024f)); }
		internal RecordedGuiClip Clone() => new RecordedGuiClip (new SKPath (Path), Antialias);
		RecordedGuiClip (SKPath path, bool antialias) { Path = path; Antialias = antialias; }
		public void Dispose() => Path.Dispose();
	}
}
