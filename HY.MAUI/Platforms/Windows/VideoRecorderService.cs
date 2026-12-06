using HY.MAUI.Interfaces;
using Microsoft.UI.Xaml.Controls;
using Org.BouncyCastle.Utilities.Encoders;
using SIPSorcery.Media;
using SIPSorceryMedia.Abstractions;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using Vpx.Net;
using Windows.Devices.Enumeration;
using Windows.Graphics.Imaging;
using Windows.Media;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;
using WinRT;

namespace HY.MAUI.Platforms.Windows
{
    [ComImport]
    [Guid("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    unsafe interface IMemoryBufferByteAccess
    {
        void GetBuffer(out byte* buffer, out uint capacity);
    }

    public class VideoRecorderService : IVideoRecorderService
    {
        MediaCapture _mediaCapture;
        MediaFrameReader _frameReader;


        VideoTestPatternSource? testSource;
        IVideoEncoder _videoEncoder;
        MediaFormatManager<VideoFormat> _formatManager;

        bool _isStarting { get; set; }
        bool _isTesting { get; set; }


        public bool IsStarting => _isStarting || _isTesting;

        public event Action<uint, byte[]> OnVideoSourceEncodedSample;
        public event Action<byte[], uint, uint, VideoPixelFormatsEnum> OnVideoSinkDecodedSample;
        public event Action<uint, int, int, byte[], VideoPixelFormatsEnum> OnVideoSourceRawSample;


        public void SetVideoEncoder(IVideoEncoder encoder)
        {
            _videoEncoder = encoder;
            _formatManager = new MediaFormatManager<VideoFormat>(IVideoRecorderService.SupportedFormats);

            // 默认VP8
            _formatManager.SetSelectedFormat(IVideoRecorderService.SupportedFormats.Find(x => x.Codec == VideoCodecsEnum.VP8));
        }

        public void RestrictFormats(Func<VideoFormat, bool> filter)
        {
            _formatManager.RestrictFormats(filter);
        }

        public void SetVideoFormat(VideoFormat format)
        {
            _formatManager.SetSelectedFormat(format);
        }

        public VideoFormat GetSelectedFormat()
        {
            return _formatManager.SelectedFormat;
        }

        public List<VideoFormat> GetVideoFormats()
        {
            return _formatManager.GetSourceFormats();
        }


        public void GotVideoFrame(IPEndPoint remoteEndPoint, uint timestamp, byte[] payload, VideoFormat format)
        {
            if (IsStarting)
            {
                IEnumerable<VideoSample> decodedFrames;

                //lock (_videoEncoder)
                {
                    decodedFrames = _videoEncoder.DecodeVideo(payload, VideoPixelFormatsEnum.I420, _formatManager.SelectedFormat.Codec) ?? [];
                }

                foreach (var decodedFrame in decodedFrames)
                {
                    OnVideoSinkDecodedSample(decodedFrame.Sample, decodedFrame.Width, decodedFrame.Height, VideoPixelFormatsEnum.Bgr);
                }
            }
        }


        public async Task<bool> StartTesting()
        {
            if (IsStarting) return false;

            testSource = new VideoTestPatternSource(_videoEncoder);
            testSource.SetVideoSourceFormat(_formatManager.SelectedFormat);

            testSource.OnVideoSourceEncodedSample += (dur, sample) => OnVideoSourceEncodedSample?.Invoke(dur, sample);
            testSource.OnVideoSourceRawSample += (dur, width, height, sample, format) =>
            {
                var i420 = PixelConverter.BGRtoI420(sample, width, height, width * 3);
                OnVideoSourceRawSample?.Invoke(dur, width, height, i420, format);
            };

            await testSource.StartVideo();

            _isTesting = true;

            return true;
        }

        public async Task<bool> StartRecording()
        {
            if (IsStarting) return false;

            // 1. 初始化 MediaCapture 对象
            _mediaCapture = new MediaCapture();

            var videos = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture);
            if (videos.Count == 0)
            {
                return await StartTesting();
            }

            var settings = new MediaCaptureInitializationSettings()
            {
                MemoryPreference = MediaCaptureMemoryPreference.Cpu,
                StreamingCaptureMode = StreamingCaptureMode.Video,
                MediaCategory = MediaCategory.Communications,
            };
            await _mediaCapture.InitializeAsync(settings);

            // 2. 获取摄像头视频源
            var frameSource = _mediaCapture.FrameSources.Values.FirstOrDefault(source => source.Info.MediaStreamType == MediaStreamType.VideoRecord);

            //// 3. 获取支持的 NV12 格式
            //var supportedFormats = frameSource.SupportedFormats.Where(format => string.Equals(format.Subtype, MediaEncodingSubtypes.Nv12, StringComparison.OrdinalIgnoreCase)).ToList();

            //// 4. 选择最接近 360x360 分辨率和 30 FPS 的格式
            //var selectedFormat = GetPrimaryFrameFormat(supportedFormats, 640, 360, 30);

            //// 5. 设置摄像头采集分辨率
            //await frameSource.SetFormatAsync(selectedFormat);

            // 6. 配置视频帧读取器
            _frameReader = await _mediaCapture.CreateFrameReaderAsync(frameSource, MediaEncodingSubtypes.Nv12, new BitmapSize(320, 320));
            _frameReader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;
            _frameReader.FrameArrived += FrameReader_FrameArrived;

            await _frameReader.StartAsync();

            _isStarting = true;

            return true;
        }

        public async Task<bool> StopRecording()
        {
            if (!IsStarting) return false;

            if (_isTesting)
            {
                await testSource.CloseVideo();
            }
            else
            {
                await _frameReader?.StopAsync();
            }

            testSource?.Dispose();
            testSource = null;

            _frameReader?.FrameArrived -= FrameReader_FrameArrived;

            _frameReader?.Dispose();
            _mediaCapture?.Dispose();

            _frameReader = null;
            _mediaCapture = null;

            _isStarting = false;
            _isTesting = false;

            return true;
        }




        private MediaFrameFormat? GetPrimaryFrameFormat(List<MediaFrameFormat> supportedFormats, int CaptureWidth, int CaptureHeight, int CaptureFrameRate)
        {
            return supportedFormats
            .OrderBy(format =>
            {
                double aspectRatio = (double)format.VideoFormat.Width / format.VideoFormat.Height;

                double targetAspectRatio = (double)CaptureWidth / CaptureHeight;

                return Math.Abs(aspectRatio - targetAspectRatio);
            })
            .ThenBy(format => Math.Abs((long)format.VideoFormat.Width * format.VideoFormat.Height - (long)CaptureWidth * CaptureHeight))
            .ThenBy(format =>
            {
                var rate = format.FrameRate;

                double fps = rate.Denominator == 0 ? 0 : (double)rate.Numerator / rate.Denominator;

                return Math.Abs(fps - CaptureFrameRate);
            })
            .FirstOrDefault();
        }



        private int _processingFrame;

        private const double VideoClockRate = 90000d;   // 视频时钟频率
        private const double DefaultVideoFps = 30d;     // 默认帧率

        private long _lastEncodedFrameTimestamp;        // 编码时间戳
        private long _lastRawFrameTimestamp;            // 本地时间戳

        private async void FrameReader_FrameArrived(MediaFrameReader sender, MediaFrameArrivedEventArgs args)
        {
            if (Interlocked.Exchange(ref _processingFrame, 1) != 0)
                return;

            using (var mediaFrameReference = sender.TryAcquireLatestFrame())
            {
                var frameTimestamp = Stopwatch.GetTimestamp();

                var videoMediaFrame = mediaFrameReference?.VideoMediaFrame;
                var softwareBitmap = videoMediaFrame?.SoftwareBitmap;

                try
                {
                    if (softwareBitmap == null && videoMediaFrame != null)
                    {
                        var videoFrame = videoMediaFrame.GetVideoFrame();
                        softwareBitmap = await SoftwareBitmap.CreateCopyFromSurfaceAsync(videoFrame.Direct3DSurface);
                    }

                    if (softwareBitmap != null)
                    {
                        int width = softwareBitmap.PixelWidth;
                        int height = softwareBitmap.PixelHeight;

                        if (softwareBitmap.BitmapPixelFormat != BitmapPixelFormat.Nv12)
                        {
                            softwareBitmap = SoftwareBitmap.Convert(softwareBitmap, BitmapPixelFormat.Nv12, BitmapAlphaMode.Ignore);
                        }

                        using (BitmapBuffer buffer = softwareBitmap.LockBuffer(BitmapBufferAccessMode.Read))
                        {
                            using (var reference = buffer.CreateReference())
                            {
                                byte[] nv12Buffer;

                                unsafe
                                {
                                    reference.As<IMemoryBufferByteAccess>().GetBuffer(out byte* dataInBytes, out uint capacity);
                                    nv12Buffer = new byte[capacity];
                                    Marshal.Copy((IntPtr)dataInBytes, nv12Buffer, 0, (int)capacity);
                                }

                                var i420 = PixelConverter.NV12toI420(nv12Buffer, width, height);

                                var task1 = Task.Run(() =>
                                {
                                    if (OnVideoSourceRawSample != null)
                                    {
                                        uint durationRtpUnits = 0;

                                        if (_lastRawFrameTimestamp != 0)
                                        {
                                            var elapsed = Stopwatch.GetElapsedTime(_lastRawFrameTimestamp, frameTimestamp).TotalSeconds;

                                            durationRtpUnits = (uint)Math.Clamp(Math.Round(elapsed * VideoClockRate), 1d, (double)uint.MaxValue);
                                        }
                                        else
                                        {
                                            durationRtpUnits = (uint)(VideoClockRate / DefaultVideoFps);
                                        }

                                        _lastRawFrameTimestamp = frameTimestamp;

                                        OnVideoSourceRawSample?.Invoke(durationRtpUnits, width, height, i420, VideoPixelFormatsEnum.I420);
                                    }
                                });

                                var task2 = Task.Run(() =>
                                {
                                    if (OnVideoSourceEncodedSample != null && _videoEncoder != null && !_formatManager.SelectedFormat.IsEmpty())
                                    {
                                        //lock (_videoEncoder)
                                        {
                                            var encodedBuffer = _videoEncoder?.EncodeVideo(width, height, i420, VideoPixelFormatsEnum.I420, _formatManager.SelectedFormat.Codec);
                                            if (encodedBuffer != null)
                                            {
                                                uint durationRtpUnits = 0;

                                                if (_lastEncodedFrameTimestamp != 0)
                                                {
                                                    var elapsed = Stopwatch.GetElapsedTime(_lastEncodedFrameTimestamp, frameTimestamp).TotalSeconds;

                                                    durationRtpUnits = (uint)Math.Clamp(Math.Round(elapsed * VideoClockRate), 1d, (double)uint.MaxValue);
                                                }
                                                else
                                                {
                                                    durationRtpUnits = (uint)(VideoClockRate / DefaultVideoFps);
                                                }

                                                _lastEncodedFrameTimestamp = frameTimestamp;

                                                OnVideoSourceEncodedSample?.Invoke(durationRtpUnits, encodedBuffer);
                                            }
                                        }
                                    }
                                });

                                await Task.WhenAll(task1, task2);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"视频帧处理异常：{ex}");
                }
                finally
                {
                    softwareBitmap?.Dispose();

                    Volatile.Write(ref _processingFrame, 0);
                }
            }


        }

    }
}
