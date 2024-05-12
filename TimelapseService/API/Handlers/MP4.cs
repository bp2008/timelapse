using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using BPUtil;
using BPUtil.MVC;
using BPUtil.SimpleHttp;
using MozJpegSharp;
using Timelapse.Configuration;
using x264net;

namespace Timelapse.API.Handlers
{
	public class MP4 : TimelapseController
	{
		private static string ffmpegPath => Globals.ApplicationDirectoryBase + "ffmpeg/ffmpeg.exe";

		public ActionResult Index()
		{
			if (!Context.httpProcessor.IsLanConnection)
				return Error("Forbidden API", "403 Forbidden");

			if (!File.Exists(ffmpegPath))
				return Error("This API requires ffmpeg.exe to be located in the ffmpeg subfolder of the Timelapse application directory.");

			string camName = Context.httpProcessor.Request.GetParam("cam");
			string startStr = Context.httpProcessor.Request.GetParam("start");
			string endStr = Context.httpProcessor.Request.GetParam("end");
			if (string.IsNullOrWhiteSpace(camName) || string.IsNullOrWhiteSpace(startStr) || string.IsNullOrWhiteSpace(endStr))
				return Error("Please provide URL parameters:\r\n\r\n"
					+ "  cam=CameraName" + "\r\n"
					+ "  start=DateTimeString" + "\r\n"
					+ "  end=DateTimeString" + "\r\n"
					+ "\r\nStart and end are inclusive." + "\r\n\r\n"
					+ "Optional URL parameters:\r\n\r\n"
					+ "  fps=FrameRate (default 15; [1-60])" + "\r\n"
					+ "  q=Quality (default 20; [0-51])" + "\r\n"
					+ "  preset=Preset (default superfast; [\"" + string.Join("\", \"", Enum.GetValues(typeof(X264Preset))) + "\"])" + "\r\n"
					+ "  view=1 (default 0; 1 to view in browser, 0 to download file)" + "\r\n"
					, "400 Bad Request");

			if (!DateTime.TryParse(startStr, out DateTime start))
				return Error("Failed to parse start date. Try, e.g. \"2024-05-01 10:00 AM\"", "400 Bad Request");

			if (!DateTime.TryParse(endStr, out DateTime end))
				return Error("Failed to parse end date. Try, e.g. \"2024-05-01 10:00 AM\"", "400 Bad Request");

			CameraSpec cs = TimelapseWrapper.cfg.GetCameraSpec(camName);
			if (cs == null || !cs.enabled)
				return Error("Camera Not Found", "404 Not Found");

			if (!IpWhitelist.IsWhitelisted(Context.httpProcessor.RemoteIPAddressStr, cs.ipWhitelist))
				return Error("Forbidden Camera", "403 Forbidden");

			int fps = Context.httpProcessor.Request.GetIntParam("fps", 15).Clamp(1, 60);
			int q = Context.httpProcessor.Request.GetIntParam("q", 15).Clamp(0, 51);
			string presetStr = Context.httpProcessor.Request.GetParam("preset");
			if (!Enum.TryParse(presetStr, true, out X264Preset x264Preset))
				x264Preset = X264Preset.superfast;

			string mp4DirBase = Globals.WritableDirectoryBase + "mp4s/";
			Directory.CreateDirectory(mp4DirBase);

			string outFileBase = cs.id + "-" + TimeUtil.GetTimeInMsSinceEpoch(start) + "-" + TimeUtil.GetTimeInMsSinceEpoch(end) + "-q" + q + "-fps" + fps + "-preset_" + x264Preset;
			// Path of raw h264 (annex-b) stream
			string outPathH264 = mp4DirBase + outFileBase + ".h264";
			// Path of MP4
			string outPathMp4Tmp = mp4DirBase + outFileBase + ".tmp.mp4";
			// Path of final MP4
			string outPathMp4 = mp4DirBase + outFileBase + ".mp4";
			try
			{
				if (!File.Exists(outPathMp4))
				{
					string[] fileListURLs = Navigation.GetUrlsForDateRange(cs, start, end);
					if (fileListURLs.Length == 0)
						return Error("No images within given range", "404 Not Found");

					if (File.Exists(outPathH264))
						File.Delete(outPathH264);
					if (File.Exists(outPathMp4Tmp))
						File.Delete(outPathMp4Tmp);

					if (!ProduceH264RawVideo(outPathH264, fileListURLs, fps, q, x264Preset))
						return Error("MP4 creation failed to write any frames from input set of " + fileListURLs.Length + " images.");

					//RemuxWithBuggySharpMp4Parser(outPathH264, outPathMp4Tmp, outPathMp4Tmp2);

					RemuxWithFfmpeg(outPathH264, outPathMp4Tmp, fps);

					if (File.Exists(outPathMp4Tmp))
					{
						File.Move(outPathMp4Tmp, outPathMp4);
						File.Delete(outPathH264);
					}
					else
						throw new Exception("ffmpeg remux failed to produce the expected output file.");
				}
				string mime = Context.httpProcessor.Request.GetBoolParam("view") ? null : "application/octet-stream";
				Context.httpProcessor.Response.StaticFile(outPathMp4, new StaticFileOptions()
				{
					ContentTypeOverride = mime,
					DownloadAs = outFileBase + ".mp4"
				});
				return null;
			}
			catch (Exception ex)
			{
				Logger.Debug(ex);
				return Error(ex.Message);
			}
		}

		private bool ProduceH264RawVideo(string outPathH264, string[] fileListURLs, int fps, int q, X264Preset x264Preset)
		{

			bool wroteAnyFrames = false;
			using (FileStream fsOut = new FileStream(outPathH264, FileMode.Create, FileAccess.Write, FileShare.Read))
			using (TJDecompressor decomp = new TJDecompressor())
			{
				// Get Jpeg data
				byte[] initialJpegData = WebServerUtil.GetImageData(fileListURLs[0]);
				// Decompress Jpeg
				decomp.Decompress(initialJpegData, TJPixelFormat.RGB, TJFlags.None, out int initialWidth, out int initialHeight, out int initialStride);

				// Create an X264Net instance. Be sure to dispose it when finished, either by calling Dispose() on it, or by creating it in a using block.
				X264Options options = new X264Options(initialWidth, initialHeight);
				options.ConstantBitRate = false;
				options.MaxBitRate = 0;
				options.Quality = q;
				options.QualityMinimum = (q + 3).Clamp(0, 51);

				options.Preset = x264Preset;
				options.Profile = X264Profile.high;
				options.Tune = X264Tune.zerolatency;

				options.Threads = (Environment.ProcessorCount / 2).Clamp(1, 4);
				options.IntraRefresh = false;
				options.IframeInterval = 60;

				options.FPS = fps;
				using (X264Net encoder = new X264Net(options))
				{
					foreach (string url in fileListURLs)
					{
						// Get Jpeg data
						byte[] jpeg_data = WebServerUtil.GetImageData(url);

						// Decompress Jpeg
						byte[] rgb_data = decomp.Decompress(jpeg_data, TJPixelFormat.RGB, TJFlags.None, out int width, out int height, out int stride);

						if (initialWidth == width && initialHeight == height)
						{
							// Encode H.264 frame
							byte[][] nal_units = encoder.EncodeFrame(rgb_data);

							// Write frame to file
							foreach (byte[] nal in nal_units)
							{
								//byte[] nalNoHeader;
								//if (nal.Length >= 3 && nal[0] == 0 && nal[1] == 0 && nal[2] == 1)
								//	nalNoHeader = ByteUtil.SubArray(nal, 3, nal.Length - 3);
								//else if (nal.Length >= 4 && nal[0] == 0 && nal[1] == 0 && nal[2] == 0 && nal[3] == 1)
								//	nalNoHeader = ByteUtil.SubArray(nal, 4, nal.Length - 4);
								//else
								//{
								//	List<string> byteStrs = new List<string>();
								//	for (int i = 0; i < nal.Length && i < 4; i++)
								//		byteStrs.Add(nal[i].ToString());

								//	throw new Exception("Unexpected NAL header: " + string.Join(", ", byteStrs));
								//}
								fsOut.Write(nal, 0, nal.Length);
								wroteAnyFrames = true;
							}
						}
						else
							Logger.Info("MP4 creation is dropping image \"" + url + "\" because it had size " + width + "x" + height + ". Expected " + initialWidth + "x" + initialHeight + ".");
					}
				}
			}

			return wroteAnyFrames;
		}

		private void RemuxWithFfmpeg(string outPathH264, string outPathMp4Tmp2, int fps)
		{
			ProcessRunnerOptions options = new ProcessRunnerOptions();
			options.priority = System.Diagnostics.ProcessPriorityClass.BelowNormal;
			options.CreateNoWindow = true;
			int exitCode = ProcessRunner.RunProcessAndWait(ffmpegPath, "-i \"" + outPathH264 + "\" -r " + fps + " -c:v copy -movflags +faststart \"" + outPathMp4Tmp2 + "\"", out string std, out string err, options);
			if (exitCode != 0)
			{
				Logger.Info("MP4 remux may have failed.  ffmpeg returned exit code " + exitCode + Environment.NewLine
					+ "std:" + Environment.NewLine + std + Environment.NewLine
					+ "err:" + Environment.NewLine + err);
			}
		}

		//private static void RemuxWithBuggySharpMp4Parser(string outPathH264, string outPathMp4Tmp, string outPathMp4Tmp2)
		//{
		//	// Remux raw h264 to MP4
		//	using (ByteStream inputFile = new ByteStream(File.OpenRead(outPathH264)))
		//	using (ByteStream outputFile = new ByteStream(File.Create(outPathMp4Tmp)))
		//	{
		//		H264AnnexBTrack h264Track = new H264AnnexBTrack(inputFile);
		//		StandardMp4Writer mp4Writer = new StandardMp4Writer(new List<StreamingTrack>() { h264Track }, outputFile);
		//		try
		//		{
		//			h264Track.call();
		//		}
		//		finally
		//		{
		//			try
		//			{
		//				h264Track.close();
		//			}
		//			catch (Exception)
		//			{
		//				// The mp4 writer is a bit buggy and can throw an exception when calling this method.
		//			}
		//			try
		//			{
		//				mp4Writer.close();
		//			}
		//			catch (Exception)
		//			{
		//				// The mp4 writer is a bit buggy and can throw an exception when calling this method.
		//			}
		//		}
		//	}

		//	// Move the MOOV box to the beginning of the MP4 file
		//	using (ByteStream inputFile = new ByteStream(File.OpenRead(outPathMp4Tmp)))
		//	{
		//		Movie inputMovie = MovieCreator.build(inputFile, "inmem");
		//		Movie outputMovie = new Movie();

		//		List<Track> tracks = inputMovie.getTracks();
		//		foreach (Track track in tracks)
		//			outputMovie.addTrack(track);

		//		Container outputContainer = new DefaultMp4Builder().build(outputMovie);
		//		if (File.Exists(outPathMp4Tmp2))
		//			File.Delete(outPathMp4Tmp2);
		//		using (ByteStream outputFile = new ByteStream(File.Create(outPathMp4Tmp2)))
		//		{
		//			outputContainer.writeContainer(outputFile);
		//		}
		//	}
		//}
	}
}
