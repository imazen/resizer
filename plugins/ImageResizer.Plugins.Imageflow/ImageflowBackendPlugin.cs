using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using Imageflow.Fluent;
using ImageResizer.Configuration;
using ImageResizer.Plugins.Basic;
using Imazen.Common.Issues;
using ImageResizer.ExtensionMethods;
using ImageResizer.Resizing;
using ImageResizer.Plugins.Imageflow.Watermarks;
using ImageResizer.Plugins.Licensing;

namespace ImageResizer.Plugins.Imageflow
{
    public class ImageflowBackendPlugin : BuilderExtension, IPlugin, IIssueProvider, IFileExtensionPlugin, IQuerystringPlugin, IPluginModifiesRequestCacheKey, IPluginSupportsOutputFileTypes, ILicensedPlugin
    {

        /// <summary>
        /// Change this whenever the logic around builder selection changes, or when imageflow does.
        /// </summary>
        private const string ImageflowCacheVersionKey = "1";
        
        private readonly ICollection<string> _supportedBuilderStrings =
            new List<string>(new[] { "wic", "freeimage", "imageflow" });

        private readonly bool _defaultBuilder = true;

        private const int MaxRiapiListCommas = 16;
        private const int MaxRiapiListValueLength = 512;

        // Every RIAPI key parsed via split(',') in imageflow_riapi/src/ir4/parsing.rs.
        private static readonly HashSet<string> CommaListRiapiKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "c",
            "crop",
            "s.roundcorners",
            "c.gravity",
            "anchor",
        };

        /// <summary>
        /// Maximum source image input size in bytes before processing is rejected.
        /// Defaults to 256 MiB. Set to <c>null</c> to disable the managed input size limit.
        /// </summary>
        public long? MaxInputBytes { get; set; } = 256L * 1024 * 1024;
        
        private WatermarkAdapter _watermarkAdapter;
        private WatermarkLoader _watermarkLoader;

        public ImageflowBackendPlugin()
        {
        }

        public ImageflowBackendPlugin(NameValueCollection args)
        {
            _defaultBuilder = args.Get<bool>("defaultBuilder", true);
            _supportedBuilderStrings = args.GetAsString("builderStrings", "imageflow,wic,freeimage")
                .Split(new[] { ',' }, StringSplitOptions.None);
            var maxBytesStr = args["maxInputBytes"];
            if (!string.IsNullOrWhiteSpace(maxBytesStr))
            {
                if (long.TryParse(maxBytesStr, out var maxBytes) && maxBytes > 0)
                {
                    MaxInputBytes = maxBytes;
                }
                else if (maxBytesStr.Equals("unlimited", StringComparison.OrdinalIgnoreCase) ||
                         maxBytesStr.Equals("none", StringComparison.OrdinalIgnoreCase))
                {
                    MaxInputBytes = null;
                }
            }
        }

        public ImageFileType GuessOutputFileTypeIfSupported(Instructions commands, string virtualPath)
        {
            //TODO: review and test
            //The alternate implementation in DefaultEncoder is way more complicated
            
            var format = Path.GetExtension(virtualPath).Trim('.', ' ');
            if (!string.IsNullOrWhiteSpace(commands.Format))
            {
                format = commands.Format;
            }

            format = format.ToLowerInvariant();
            
            if (format == "webp")
            {
                //TODO: Technically we should only return this if the builder will actually handle the request
                
                return new ImageFileType() { MimeType = "image/webp", Extension = "webp" };
            }
            if (format == "jpg" || format == "jpeg")
            {
                return new ImageFileType() { MimeType = "image/jpeg", Extension = "jpg" };
            }
            if (format == "png")
            {
                return new ImageFileType() { MimeType = "image/png", Extension = "png" };
            }
            if (format == "gif")
            {
                return new ImageFileType() { MimeType = "image/gif", Extension = "gif" };
            }

            return null;
        }

        private Config c;

        public IPlugin Install(Config c)
        {
            LicenseEnforcer.EnsureInstalled(c);
            c.Plugins.add_plugin(this);
            this.c = c;
            
            // Initialize watermark adapter
            _watermarkAdapter = new WatermarkAdapter(c);
            _watermarkLoader = new WatermarkLoader(c);
            
            return this;
        }

        public bool Uninstall(Config c)
        {
            c.Plugins.remove_plugin(this);
            return true;
        }


        public IEnumerable<IIssue> GetIssues()
        {
            // Include watermark adapter issues
            if (_watermarkAdapter != null)
            {
                return _watermarkAdapter.GetIssues();
            }
            return Enumerable.Empty<IIssue>();
        }

        private static readonly string[] FileExtensions = {"webp", "jpg", "jpeg", "png", "gif", "jfif"};
        public IEnumerable<string> GetSupportedFileExtensions()
        {
            return FileExtensions;
        }

        private bool ShouldBuild(string builderString)
        {
            if (string.IsNullOrWhiteSpace(builderString) && _defaultBuilder) return true;

            return _supportedBuilderStrings.Any(val => val.Equals(builderString, StringComparison.OrdinalIgnoreCase));
        }


        private void ResolvePathAndCreateDir(string templatePath, ImageJob job, BuildDecodeResult firstDecodeResult,
            BuildEncodeResult result)
        {
            //Make physical and resolve variable references all at the same time.
            job.FinalPath = job.ResolveTemplatedPath(job.Dest as string,
                delegate(string var)
                {
                    if ("ext".Equals(var, StringComparison.OrdinalIgnoreCase)) return result.PreferredExtension;
                    if ("width".Equals(var, StringComparison.OrdinalIgnoreCase)) return result.Width.ToString();
                    if ("height".Equals(var, StringComparison.OrdinalIgnoreCase)) return result.Height.ToString();
                    return null;
                });
            //If requested, auto-create the parent directory(ies)
            if (job.CreateParentDirectory)
            {
                var dirName = Path.GetDirectoryName(job.FinalPath);
                if (dirName != null && !Directory.Exists(dirName))
                    Directory.CreateDirectory(dirName);
            }
        }

        internal static void ValidateRiapiInstructions(Instructions instructions, string commandString)
        {
            if (instructions != null)
            {
                foreach (string key in instructions.AllKeys)
                {
                    if (string.IsNullOrEmpty(key) || !CommaListRiapiKeys.Contains(key))
                    {
                        continue;
                    }

                    var value = instructions[key];
                    if (string.IsNullOrEmpty(value))
                    {
                        continue;
                    }

                    if (value.Length > MaxRiapiListValueLength)
                    {
                        throw new ArgumentException(
                            $"RIAPI parameter '{key}' exceeds maximum allowed length ({MaxRiapiListValueLength} characters).",
                            nameof(instructions));
                    }

                    var commas = 0;
                    for (var i = 0; i < value.Length; i++)
                    {
                        if (value[i] == ',' && ++commas > MaxRiapiListCommas)
                        {
                            throw new ArgumentException(
                                $"RIAPI parameter '{key}' contains too many comma-separated values (maximum {MaxRiapiListCommas + 1}).",
                                nameof(instructions));
                        }
                    }
                }
            }

            if (!string.IsNullOrEmpty(commandString))
            {
                if (!Uri.TryCreate("https://fakeurl/img.jpg?" + commandString, UriKind.Absolute, out _))
                {
                    throw new ArgumentException("The image command string is not a valid URI query.", nameof(commandString));
                }
            }
        }

        private SecurityOptions BuildSecurityOptions()
        {
            var sizeLimiting = c?.Plugins?.Get<SizeLimiting>();
            var limits = sizeLimiting?.Limits;
            if (limits != null &&
                limits.TotalBehavior == SizeLimits.TotalSizeBehavior.ThrowException &&
                limits.TotalSize.Width > 0 &&
                limits.TotalSize.Height > 0)
            {
                var maxMegapixels = (float)Math.Ceiling(
                    (double)limits.TotalSize.Width * limits.TotalSize.Height / 1_000_000.0);
                return new SecurityOptions()
                    .SetMaxEncodeSize(new FrameSizeLimit(
                        (uint)limits.TotalSize.Width,
                        (uint)limits.TotalSize.Height,
                        maxMegapixels));
            }
            return null;
        }

        private void DoJobWithImageflow(Stream source, ImageJob job)
        {
            //TODO: we should probably optimize this so instead of copying the unmanaged memory to a memory stream then
            //To the actual output, that we wrap it in StreamDestination

            // The command string we're passing to Imageflow
            var commandString = job.Instructions.ToQueryString().Trim('?');
            ValidateRiapiInstructions(job.Instructions, commandString);

            var maxInputBytes = MaxInputBytes;
            if (maxInputBytes.HasValue && source.CanSeek && source.Length - source.Position > maxInputBytes.Value)
            {
                throw new InvalidOperationException(
                    $"Source image exceeds maximum allowed size of {maxInputBytes.Value} bytes.");
            }

            var disposables = new List<IDisposable>();
            try{
            using (var imageflowJob = new global::Imageflow.Fluent.ImageJob())
            {
                // Set up primary source (bounded when MaxInputBytes is configured so non-seekable streams are capped too)
                var inputStream = maxInputBytes.HasValue && !source.CanSeek
                    ? new NonClosingBoundedReadStream(source, maxInputBytes.Value)
                    : source;
                var primarySource = inputStream.CanSeek && inputStream.Position == 0
                    ? BufferedStreamSource.BorrowEntireStream(inputStream)
                    : BufferedStreamSource.BorrowStreamRemainder(inputStream);
                
                // Get watermarks if any
                var watermarks = GetWatermarks(job.Instructions, disposables);
                
                BuildEndpoint builder;
                if (watermarks != null && watermarks.Count > 0)
                {
                    builder = imageflowJob.BuildCommandString(primarySource, new BytesDestination(), commandString, watermarks);
                }
                else
                {
                    builder = imageflowJob.BuildCommandString(primarySource, new BytesDestination(), commandString);
                }
                
                var finishBuilder = builder.Finish();
                var securityOptions = BuildSecurityOptions();
                if (securityOptions != null)
                {
                    finishBuilder = finishBuilder.SetSecurityOptions(securityOptions);
                }
                var jobResult = finishBuilder.InProcessAsync().GetAwaiter().GetResult();

                var firstDecodeResult = jobResult.DecodeResults.First();
                var firstEncodeResult = jobResult.EncodeResults.First();

                job.ResultInfo["result.ext"] = firstEncodeResult.PreferredExtension ?? "jpg"; //Leaving this null causes the request to fail later;
                job.ResultInfo["result.mime"] = firstEncodeResult.PreferredMimeType ?? "image/jpeg"; //Leaving this null causes the request to fail later;
                job.ResultInfo["source.width"] = firstDecodeResult.Width;
                job.ResultInfo["source.height"] = firstDecodeResult.Height;
                job.ResultInfo["final.width"] = firstEncodeResult.Width;
                job.ResultInfo["final.height"] = firstEncodeResult.Height;

                var encodeBytesObject = firstEncodeResult.TryGetBytes();
                if (encodeBytesObject?.Array == null)
                    throw new InvalidOperationException("Encoded bytes not available");
                var encodeBytes = encodeBytesObject.Value;


                switch (job.Dest)
                {
                    case string dest:
                    {
                        ResolvePathAndCreateDir(dest, job, firstDecodeResult, firstEncodeResult);
                        using (var fs = new FileStream(job.FinalPath, FileMode.OpenOrCreate, FileAccess.Write,
                                   FileShare.None))
                        {
                            fs.Write(encodeBytes.Array ?? throw new InvalidOperationException(), encodeBytes.Offset,
                                encodeBytes.Count);
                        }

                        break;
                    }
                    case Stream dest:
                    {
                        var outputStream = dest;
                        outputStream.Write(encodeBytes.Array ?? throw new InvalidOperationException(),
                            encodeBytes.Offset, encodeBytes.Count);
                        break;
                    }
                    default:
                        throw new NotSupportedException("We should have filtered these out already");
                }
            }
            }
            finally{
                foreach (var disposable in disposables)
                {
                    disposable.Dispose();
                }
            }
        }
        
        /// <summary>
        /// Gets watermarks for the image job
        /// </summary>
        private List<InputWatermark> GetWatermarks(Instructions settings, List<IDisposable> disposables)
        {
            if (_watermarkAdapter == null) return null;
            
            var watermarkStr = settings["watermark"];
            if (string.IsNullOrEmpty(watermarkStr)) return null;
            
            var watermarkNames = _watermarkAdapter.ParseWatermarkNames(watermarkStr);
            var watermarkConfigs = _watermarkAdapter.GetWatermarkOptions(watermarkNames);
            
            var watermarks = new List<InputWatermark>();
    
            foreach (var (options, path, preprocessing, cacheKey) in watermarkConfigs)
            {
                // Load watermark image using the executor
                var watermarkSource = _watermarkLoader.LoadWatermarkImage(c.CurrentImageBuilder,path, preprocessing);
                
                if (watermarkSource != null)
                {
                    disposables.Add(watermarkSource);
                    watermarks.Add(new InputWatermark(watermarkSource, options));
                }
            }
            
            return watermarks.Count > 0 ? watermarks : null;
        }

        /// <summary>
        ///     Adds alternate pipeline based on Imageflow.
        ///     This method doesn't handle job.DisposeSource or job.DesposeDest or settings filtering, that's handled by
        ///     ImageBuilder.
        ///     Handles all the work for turning 'source' into a byte[]/long pair.
        /// </summary>
        /// <param name="job"></param>
        /// <returns></returns>
        protected override RequestedAction BuildJob(ImageJob job)
        {
            //!!Bump ImageflowCacheVersionKey whenever we change this logic!!
            //It's not part URL rewriting so it doesn't change the cache key otherwise
            
            //Don't get involved if we're specifically not wanted.
            var builderString = job.Instructions["builder"];
            if (!ShouldBuild(builderString)) return RequestedAction.None;

            var weCanOutputThis = job.Dest is Stream || job.Dest is string;
            if (!weCanOutputThis) return RequestedAction.None;
     
            //Imageflow doesn't support TIFF OR BMP files, so use the default builder.
            if (job.SourcePathData != null &&
                (job.SourcePathData.EndsWith(".tif", StringComparison.OrdinalIgnoreCase) ||
                 job.SourcePathData.EndsWith(".tiff", StringComparison.OrdinalIgnoreCase) ||
                 job.SourcePathData.EndsWith(".tff", StringComparison.OrdinalIgnoreCase) ||
                 job.SourcePathData.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase)))
            {
                return RequestedAction.None;
            }
            //Imageflow doesn't support certain other querystring commands, so use the default builder for those, also
            var integerCommands = new[] { "paddingWidth", "paddingHeight", "margin", "borderWidth" };

            var usesBordersOrPadding = integerCommands
                .Select(key => job.Instructions[key])
                .Where(val => !string.IsNullOrWhiteSpace(val))
                .Any(val => int.TryParse(val, out var intVal) && intVal > 0);
            
            
            if (usesBordersOrPadding) return RequestedAction.None;

            //Imageflow doesn't support rotation except in intervals of 90.
            var rotationAngle = job.Instructions["rotate"];
            if (!string.IsNullOrWhiteSpace(rotationAngle))
            {
                if (int.TryParse(job.Instructions["rotate"], out var degrees) && degrees % 90 != 0)
                    return RequestedAction.None;
            } 
            //Imageflow doesn't support GIF frame selection
            if (!string.IsNullOrWhiteSpace(job.Instructions["frame"]))
            {
                return RequestedAction.None;
            }
            //Imageflow doesn't support paddingColor, just &bgcolor
            if (!string.IsNullOrWhiteSpace(job.Instructions["paddingColor"]))
            {
                return RequestedAction.None;
            }

            // Acquire the stream and handle its disposal and position as requested.
            Stream s = null;
            var disposeStream = !(job.Source is Stream);
            long originalPosition = 0;
            var restoreStreamPosition = false;
            try
            {
                //Get a Stream instance for the job
                s = c.CurrentImageBuilder.GetStreamFromSource(job.Source, new ResizeSettings(job.Instructions), ref disposeStream, out var path,
                    out restoreStreamPosition);
                if (s == null) return RequestedAction.None; //We don't support the source object!

                if (job.ResetSourceStream) restoreStreamPosition = true;
                // Store the file path associated with the stream
                job.SourcePathData = path;

                //Save the original stream position
                originalPosition = restoreStreamPosition ? s.Position : -1;

                //TODO: magic byte detection would be better; but we can't transfer the stream to the other builder
                // if (s.CanSeek)
                // {
                //     //TODO use await
                //
                //     var first12 = new byte[12];
                //     var bytesRead = s.Read(first12, 0, 12);
                //     s.Seek(0, SeekOrigin.Begin);
                //     if (bytesRead >= 12)
                //     {
                //         var type = new Imazen.Common.FileTypeDetection.FileTypeDetector().GuessMimeType(first12);
                //         if (type == "image/tiff") return RequestedAction.None;
                //     }
                //     
                // }

                DoJobWithImageflow(s, job);
                return RequestedAction.Cancel;
            }
            finally
            {
                if (s != null && restoreStreamPosition && s.CanSeek) s.Seek(originalPosition, SeekOrigin.Begin);
                if (disposeStream && s != null) s.Dispose();
            }
        }

        
        public IEnumerable<string> GetSupportedQuerystringKeys()
        {
            //Some commands are only modifier commands, and shouldn't trigger processing without other commands present.
            // return new[] {"mode", "anchor",  "cropxunits", "cropyunits", "stretch", 
            //     "down.colorspace","up.colorspace","jpeg_idct_downscale_linear", 
            //     "decoder.min_precise_scaling_ratio", "scale",  "ignoreicc" };

            return new[] { "flip", "sflip",
                "quality", "zoom", "dpr", "crop", 
                "w", "h", "width", "height", "maxwidth", "maxheight", "format",
                "srotate", "rotate",  "webp.lossless", "webp.quality",
                "watermark", "s.invert", "s.sepia", 
                "s.grayscale", "s.alpha", "s.brightness", "s.contrast", "s.saturation", 
                "trim.threshold", "trim.percentpadding", "a.balancewhite",  "jpeg.progressive",
                "preset", "s.roundcorners"};
        }

        public string ModifyRequestCacheKey(string currentKey, string virtualPath, NameValueCollection queryString)
        {
            var watermarkStr = queryString["watermark"];
            if (!string.IsNullOrEmpty(watermarkStr) && _watermarkAdapter != null)
            {
                var watermarkNames = _watermarkAdapter.ParseWatermarkNames(watermarkStr);
                var watermarkConfigs = _watermarkAdapter.GetWatermarkOptions(watermarkNames);
                if (watermarkConfigs.Count > 0)
                {
                    var watermarkCacheKey = string.Join("|", watermarkConfigs.Select(c => c.cacheKey));
                    if (!string.IsNullOrEmpty(watermarkCacheKey))
                        currentKey += "|wm:" + watermarkCacheKey;
                }
            }
            
            return currentKey + "|imageflow" + ImageflowCacheVersionKey; //TODO: combine with a cache key breaker returned from imageflow.dll itself.
            // Simply by being installed it invalidates the old GDI results. This is very good. 
        }

        public IEnumerable<string> LicenseFeatureCodes => new[] { "R_Performance", "All_Products_Pack", "R_Imageflow" };

        private sealed class NonClosingBoundedReadStream : Stream
        {
            private readonly Stream _inner;
            private readonly long _maxBytes;
            private long _totalRead;

            public NonClosingBoundedReadStream(Stream inner, long maxBytes)
            {
                _inner = inner;
                _maxBytes = maxBytes;
            }

            public override bool CanRead => _inner.CanRead;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }
            public override void Flush() => _inner.Flush();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override int Read(byte[] buffer, int offset, int count)
            {
                var read = _inner.Read(buffer, offset, count);
                if (read > 0)
                {
                    _totalRead += read;
                    if (_totalRead > _maxBytes)
                    {
                        throw new InvalidOperationException(
                            $"Source image exceeds maximum allowed size of {_maxBytes} bytes.");
                    }
                }
                return read;
            }

            public override async System.Threading.Tasks.Task<int> ReadAsync(
                byte[] buffer, int offset, int count, System.Threading.CancellationToken cancellationToken)
            {
                var read = await _inner.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
                if (read > 0)
                {
                    _totalRead += read;
                    if (_totalRead > _maxBytes)
                    {
                        throw new InvalidOperationException(
                            $"Source image exceeds maximum allowed size of {_maxBytes} bytes.");
                    }
                }
                return read;
            }
        }
    }
}