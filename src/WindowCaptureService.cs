using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;

namespace GameTranslator
{
    /// <summary>
    /// Per-window GPU capture via Windows.Graphics.Capture (WGC).
    /// Captures ONLY the target game window's DWM surface — completely blind to our own
    /// SubtitleOverlayWindow stacked on top, so user screenshots/recordings can capture the
    /// overlaid Chinese subtitles while OCR always sees a 100% clean, cursor-free game frame.
    /// Falls back cleanly (returns null) if WGC is unavailable on the target window.
    /// </summary>
    public sealed class WindowCaptureService : IDisposable
    {
        private static readonly Guid IID_IDXGIDevice = new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
        private static readonly Guid IID_ID3D11Texture2D = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
        private static readonly Guid IID_IGraphicsCaptureItemInterop = new Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
        private static readonly Guid IID_IGraphicsCaptureItem = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");
        private static readonly Guid IID_IDirect3DDxgiInterfaceAccess = new Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");

        private const uint D3D_DRIVER_TYPE_HARDWARE = 1;
        private const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
        private const uint D3D11_SDK_VERSION = 7;
        private const uint D3D11_USAGE_STAGING = 3;
        private const uint D3D11_CPU_ACCESS_READ = 0x20000;
        private const uint D3D11_MAP_READ = 1;
        private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;

        [StructLayout(LayoutKind.Sequential)]
        private struct D3D11_TEXTURE2D_DESC
        {
            public uint Width;
            public uint Height;
            public uint MipLevels;
            public uint ArraySize;
            public uint Format;
            public uint SampleCount;
            public uint SampleQuality;
            public uint Usage;
            public uint BindFlags;
            public uint CPUAccessFlags;
            public uint MiscFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3D11_MAPPED_SUBRESOURCE
        {
            public IntPtr pData;
            public uint RowPitch;
            public uint DepthPitch;
        }

        [DllImport("d3d11.dll")]
        private static extern int D3D11CreateDevice(
            IntPtr pAdapter, uint DriverType, IntPtr Software, uint Flags,
            IntPtr pFeatureLevels, uint FeatureLevels, uint SDKVersion,
            out IntPtr ppDevice, out uint pFeatureLevel, out IntPtr ppImmediateContext);

        [DllImport("d3d11.dll")]
        private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

        [DllImport("combase.dll", PreserveSig = true)]
        private static extern int RoInitialize(int initType);

        [DllImport("combase.dll", PreserveSig = true)]
        private static extern int WindowsCreateString([MarshalAs(UnmanagedType.LPWStr)] string sourceString, uint length, out IntPtr hstring);

        [DllImport("combase.dll", PreserveSig = true)]
        private static extern int WindowsDeleteString(IntPtr hstring);

        [DllImport("combase.dll", PreserveSig = true)]
        private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out Native.RECT pvAttribute, int cbAttribute);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int CreateForWindowDelegate(IntPtr thisPtr, IntPtr hwnd, ref Guid iid, out IntPtr result);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetInterfaceDelegate(IntPtr thisPtr, ref Guid iid, out IntPtr result);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int CreateTexture2DDelegate(IntPtr pDevice, ref D3D11_TEXTURE2D_DESC pDesc, IntPtr pInitialData, out IntPtr ppTexture2D);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void GetDescDelegate(IntPtr pTex, out D3D11_TEXTURE2D_DESC pDesc);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void CopyResourceDelegate(IntPtr pCtx, IntPtr pDst, IntPtr pSrc);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int MapDelegate(IntPtr pCtx, IntPtr pResource, uint subresource, uint mapType, uint mapFlags, out D3D11_MAPPED_SUBRESOURCE pMapped);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void UnmapDelegate(IntPtr pCtx, IntPtr pResource, uint subresource);

        private readonly Action<string> _log;
        private bool _d3dReady;
        private bool _d3dFailed;
        private IntPtr _d3dDevice = IntPtr.Zero;
        private IntPtr _d3dContext = IntPtr.Zero;
        private IDirect3DDevice _winrtDevice;

        private IntPtr _targetHwnd = IntPtr.Zero;
        private IntPtr _failedHwnd = IntPtr.Zero;
        private DateTime _failedUntilUtc = DateTime.MinValue;
        private GraphicsCaptureItem _item;
        private Direct3D11CaptureFramePool _framePool;
        private GraphicsCaptureSession _session;
        private SizeInt32 _poolSize;
        private readonly object _sync = new object();
        private volatile bool _itemClosed;

        private IntPtr _stagingTex = IntPtr.Zero;
        private uint _stagingW;
        private uint _stagingH;
        private uint _stagingFmt;

        private byte[] _cachedBgra;
        private int _cachedW;
        private int _cachedH;

        public bool IsActive { get { lock (_sync) { return _session != null && !_itemClosed && _cachedBgra != null; } } }

        public WindowCaptureService(Action<string> log = null)
        {
            _log = log;
        }

        private void Log(string msg)
        {
            if (_log != null) { try { _log(msg); } catch { } }
        }

        private static T GetVtblMethod<T>(IntPtr comPtr, int slot) where T : class
        {
            IntPtr vtbl = Marshal.ReadIntPtr(comPtr);
            IntPtr fn = Marshal.ReadIntPtr(vtbl, slot * IntPtr.Size);
            return Marshal.GetDelegateForFunctionPointer(fn, typeof(T)) as T;
        }

        private bool EnsureD3D()
        {
            if (_d3dReady) return true;
            if (_d3dFailed) return false;
            try
            {
                try { RoInitialize(1); } catch { }
                uint fl;
                int hr = D3D11CreateDevice(IntPtr.Zero, D3D_DRIVER_TYPE_HARDWARE, IntPtr.Zero,
                    D3D11_CREATE_DEVICE_BGRA_SUPPORT, IntPtr.Zero, 0, D3D11_SDK_VERSION,
                    out _d3dDevice, out fl, out _d3dContext);
                if (hr < 0 || _d3dDevice == IntPtr.Zero || _d3dContext == IntPtr.Zero)
                {
                    Log(string.Format("WGC D3D11CreateDevice failed hr=0x{0:X8}", hr));
                    _d3dFailed = true;
                    return false;
                }

                IntPtr dxgiDev;
                Guid gDxgi = IID_IDXGIDevice;
                hr = Marshal.QueryInterface(_d3dDevice, ref gDxgi, out dxgiDev);
                if (hr < 0 || dxgiDev == IntPtr.Zero)
                {
                    Log(string.Format("WGC QI IDXGIDevice failed hr=0x{0:X8}", hr));
                    _d3dFailed = true;
                    return false;
                }

                IntPtr winrtPtr;
                try
                {
                    hr = CreateDirect3D11DeviceFromDXGIDevice(dxgiDev, out winrtPtr);
                }
                finally
                {
                    Marshal.Release(dxgiDev);
                }
                if (hr < 0 || winrtPtr == IntPtr.Zero)
                {
                    Log(string.Format("WGC CreateDirect3D11DeviceFromDXGIDevice failed hr=0x{0:X8}", hr));
                    _d3dFailed = true;
                    return false;
                }

                try
                {
                    _winrtDevice = (IDirect3DDevice)Marshal.GetObjectForIUnknown(winrtPtr);
                }
                finally
                {
                    Marshal.Release(winrtPtr);
                }
                _d3dReady = (_winrtDevice != null);
                if (!_d3dReady) _d3dFailed = true;
                return _d3dReady;
            }
            catch (Exception ex)
            {
                Log("WGC EnsureD3D error: " + ex.Message);
                _d3dFailed = true;
                return false;
            }
        }

        private static GraphicsCaptureItem CreateItemForWindow(IntPtr hwnd, out int hrOut)
        {
            hrOut = 0;
            string className = "Windows.Graphics.Capture.GraphicsCaptureItem";
            IntPtr hstr = IntPtr.Zero;
            IntPtr factory = IntPtr.Zero;
            IntPtr itemPtr = IntPtr.Zero;
            try
            {
                hrOut = WindowsCreateString(className, (uint)className.Length, out hstr);
                if (hrOut < 0) return null;

                Guid iidInterop = IID_IGraphicsCaptureItemInterop;
                hrOut = RoGetActivationFactory(hstr, ref iidInterop, out factory);
                if (hrOut < 0 || factory == IntPtr.Zero) return null;

                var createForWindow = GetVtblMethod<CreateForWindowDelegate>(factory, 3);
                Guid iidItem = IID_IGraphicsCaptureItem;
                hrOut = createForWindow(factory, hwnd, ref iidItem, out itemPtr);
                if (hrOut < 0 || itemPtr == IntPtr.Zero) return null;

                return Marshal.GetObjectForIUnknown(itemPtr) as GraphicsCaptureItem;
            }
            finally
            {
                if (itemPtr != IntPtr.Zero) Marshal.Release(itemPtr);
                if (factory != IntPtr.Zero) Marshal.Release(factory);
                if (hstr != IntPtr.Zero) WindowsDeleteString(hstr);
            }
        }

        private void OnItemClosed(GraphicsCaptureItem sender, object args)
        {
            _itemClosed = true;
        }

        private void CloseSession()
        {
            try { if (_item != null) _item.Closed -= OnItemClosed; } catch { }
            try { if (_session != null) _session.Dispose(); } catch { }
            try { if (_framePool != null) _framePool.Dispose(); } catch { }
            _session = null;
            _framePool = null;
            _item = null;
            _targetHwnd = IntPtr.Zero;
            _itemClosed = false;
            _cachedBgra = null;
            _cachedW = 0;
            _cachedH = 0;
        }

        private void ReleaseStaging()
        {
            if (_stagingTex != IntPtr.Zero)
            {
                try { Marshal.Release(_stagingTex); } catch { }
                _stagingTex = IntPtr.Zero;
            }
            _stagingW = 0;
            _stagingH = 0;
            _stagingFmt = 0;
        }

        private bool StartSession(IntPtr hwnd)
        {
            CloseSession();
            if (!EnsureD3D()) return false;

            try
            {
                int hr;
                _item = CreateItemForWindow(hwnd, out hr);
                if (_item == null)
                {
                    Log(string.Format("WGC CreateForWindow(0x{0:X}) failed hr=0x{1:X8}", hwnd.ToInt64(), hr));
                    return false;
                }
                SizeInt32 sz = _item.Size;
                if (sz.Width <= 0 || sz.Height <= 0)
                {
                    _item = null;
                    return false;
                }
                _itemClosed = false;
                try { _item.Closed += OnItemClosed; } catch { }

                _framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                    _winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, sz);
                _poolSize = sz;
                _session = _framePool.CreateCaptureSession(_item);

                bool cursorOff = false;
                bool borderOff = false;
                try { _session.IsCursorCaptureEnabled = false; cursorOff = true; } catch { }
                try { _session.IsBorderRequired = false; borderOff = true; } catch { }

                _session.StartCapture();
                _targetHwnd = hwnd;
                Log(string.Format("WGC started hwnd=0x{0:X} size={1}x{2} cursorOff={3} borderOff={4}",
                    hwnd.ToInt64(), sz.Width, sz.Height, cursorOff, borderOff));
                return true;
            }
            catch (Exception ex)
            {
                Log("WGC StartSession error: " + ex.Message);
                CloseSession();
                return false;
            }
        }

        /// <summary>
        /// Captures the client area of hwnd via WGC (returns a freshly allocated Bitmap so detectors
        /// may safely modify it in-place). Returns null if WGC cannot capture this window.
        /// </summary>
        public Bitmap CaptureClient(IntPtr hwnd, Rectangle clientRect)
        {
            lock (_sync)
            {
                return CaptureClientLocked(hwnd, clientRect);
            }
        }

        private Bitmap CaptureClientLocked(IntPtr hwnd, Rectangle clientRect)
        {
            if (hwnd == IntPtr.Zero || clientRect.Width < 16 || clientRect.Height < 16) return null;
            if (_d3dFailed) return null;
            if (hwnd == _failedHwnd && DateTime.UtcNow < _failedUntilUtc) return null;

            bool freshStart = false;
            if (_session == null || _targetHwnd != hwnd || _itemClosed)
            {
                if (!StartSession(hwnd))
                {
                    _failedHwnd = hwnd;
                    _failedUntilUtc = DateTime.UtcNow.AddSeconds(5);
                    return null;
                }
                freshStart = true;
            }

            try
            {
                Direct3D11CaptureFrame latest = DrainLatestFrame();
                if (latest == null && freshStart)
                {
                    // Wait briefly for the very first DWM frame after StartCapture()
                    for (int attempt = 0; attempt < 20 && latest == null && !_itemClosed; attempt++)
                    {
                        Thread.Sleep(15);
                        latest = DrainLatestFrame();
                    }
                }

                if (latest != null)
                {
                    try
                    {
                        SizeInt32 csz = latest.ContentSize;
                        if (csz.Width != _poolSize.Width || csz.Height != _poolSize.Height)
                        {
                            if (csz.Width > 0 && csz.Height > 0)
                            {
                                _framePool.Recreate(_winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, csz);
                                _poolSize = csz;
                            }
                        }
                        CopyFrameToCache(latest, hwnd, clientRect);
                    }
                    finally
                    {
                        latest.Dispose();
                    }
                }

                if (_cachedBgra == null || _cachedW != clientRect.Width || _cachedH != clientRect.Height)
                {
                    if (freshStart)
                    {
                        Log("WGC produced no initial frame; falling back to CopyFromScreen");
                        CloseSession();
                        _failedHwnd = hwnd;
                        _failedUntilUtc = DateTime.UtcNow.AddSeconds(5);
                    }
                    return null;
                }

                return CloneCachedBitmap();
            }
            catch (Exception ex)
            {
                Log("WGC CaptureClient error: " + ex.Message);
                CloseSession();
                _failedHwnd = hwnd;
                _failedUntilUtc = DateTime.UtcNow.AddSeconds(5);
                return null;
            }
        }

        private Direct3D11CaptureFrame DrainLatestFrame()
        {
            if (_framePool == null) return null;
            Direct3D11CaptureFrame latest = null;
            for (int guard = 0; guard < 16; guard++)
            {
                Direct3D11CaptureFrame next = _framePool.TryGetNextFrame();
                if (next == null) break;
                if (latest != null) latest.Dispose();
                latest = next;
            }
            return latest;
        }

        private void CopyFrameToCache(Direct3D11CaptureFrame frame, IntPtr hwnd, Rectangle clientRect)
        {
            IDirect3DSurface surface = frame.Surface;
            if (surface == null) return;

            IntPtr surfUnk = Marshal.GetIUnknownForObject(surface);
            IntPtr accessPtr = IntPtr.Zero;
            IntPtr srcTex = IntPtr.Zero;
            try
            {
                Guid iidAccess = IID_IDirect3DDxgiInterfaceAccess;
                int hr = Marshal.QueryInterface(surfUnk, ref iidAccess, out accessPtr);
                if (hr < 0 || accessPtr == IntPtr.Zero) return;

                var getInterface = GetVtblMethod<GetInterfaceDelegate>(accessPtr, 3);
                Guid iidTex = IID_ID3D11Texture2D;
                hr = getInterface(accessPtr, ref iidTex, out srcTex);
                if (hr < 0 || srcTex == IntPtr.Zero) return;

                var getDesc = GetVtblMethod<GetDescDelegate>(srcTex, 10);
                D3D11_TEXTURE2D_DESC desc;
                getDesc(srcTex, out desc);
                if (desc.Width == 0 || desc.Height == 0) return;

                if (_stagingTex == IntPtr.Zero || _stagingW != desc.Width || _stagingH != desc.Height || _stagingFmt != desc.Format)
                {
                    ReleaseStaging();
                    var stDesc = new D3D11_TEXTURE2D_DESC
                    {
                        Width = desc.Width,
                        Height = desc.Height,
                        MipLevels = 1,
                        ArraySize = 1,
                        Format = desc.Format,
                        SampleCount = 1,
                        SampleQuality = 0,
                        Usage = D3D11_USAGE_STAGING,
                        BindFlags = 0,
                        CPUAccessFlags = D3D11_CPU_ACCESS_READ,
                        MiscFlags = 0
                    };
                    var createTex = GetVtblMethod<CreateTexture2DDelegate>(_d3dDevice, 5);
                    hr = createTex(_d3dDevice, ref stDesc, IntPtr.Zero, out _stagingTex);
                    if (hr < 0 || _stagingTex == IntPtr.Zero) return;
                    _stagingW = desc.Width;
                    _stagingH = desc.Height;
                    _stagingFmt = desc.Format;
                }

                var copyRes = GetVtblMethod<CopyResourceDelegate>(_d3dContext, 47);
                copyRes(_d3dContext, _stagingTex, srcTex);

                var mapFn = GetVtblMethod<MapDelegate>(_d3dContext, 14);
                var unmapFn = GetVtblMethod<UnmapDelegate>(_d3dContext, 15);
                D3D11_MAPPED_SUBRESOURCE mapped;
                hr = mapFn(_d3dContext, _stagingTex, 0, D3D11_MAP_READ, 0, out mapped);
                if (hr < 0 || mapped.pData == IntPtr.Zero) return;

                try
                {
                    int texW = Math.Min((int)desc.Width, frame.ContentSize.Width);
                    int texH = Math.Min((int)desc.Height, frame.ContentSize.Height);
                    if (texW <= 0 || texH <= 0) return;

                    int offX = 0, offY = 0;
                    int cw = clientRect.Width;
                    int ch = clientRect.Height;

                    if (texW != cw || texH != ch)
                    {
                        Native.RECT winRc;
                        if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out winRc, Marshal.SizeOf(typeof(Native.RECT))) == 0
                            || Native.GetWindowRect(hwnd, out winRc))
                        {
                            offX = clientRect.Left - winRc.Left;
                            offY = clientRect.Top - winRc.Top;
                        }
                        if (offX < 0) offX = 0;
                        if (offY < 0) offY = 0;
                        if (offX + cw > texW) cw = Math.Max(0, texW - offX);
                        if (offY + ch > texH) ch = Math.Max(0, texH - offY);
                    }
                    if (cw <= 0 || ch <= 0) return;

                    int rowBytes = cw * 4;
                    int totalBytes = rowBytes * ch;
                    if (_cachedBgra == null || _cachedBgra.Length != totalBytes)
                        _cachedBgra = new byte[totalBytes];

                    int pitch = (int)mapped.RowPitch;
                    long basePtr = mapped.pData.ToInt64() + (long)offY * pitch + (long)offX * 4;
                    for (int y = 0; y < ch; y++)
                    {
                        Marshal.Copy(new IntPtr(basePtr + (long)y * pitch), _cachedBgra, y * rowBytes, rowBytes);
                    }
                    _cachedW = cw;
                    _cachedH = ch;
                }
                finally
                {
                    unmapFn(_d3dContext, _stagingTex, 0);
                }
            }
            finally
            {
                if (srcTex != IntPtr.Zero) Marshal.Release(srcTex);
                if (accessPtr != IntPtr.Zero) Marshal.Release(accessPtr);
                if (surfUnk != IntPtr.Zero) Marshal.Release(surfUnk);
            }
        }

        private Bitmap CloneCachedBitmap()
        {
            var bmp = new Bitmap(_cachedW, _cachedH, PixelFormat.Format32bppArgb);
            var data = bmp.LockBits(new Rectangle(0, 0, _cachedW, _cachedH), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                int rowBytes = _cachedW * 4;
                if (data.Stride == rowBytes)
                {
                    Marshal.Copy(_cachedBgra, 0, data.Scan0, _cachedBgra.Length);
                }
                else
                {
                    long dst = data.Scan0.ToInt64();
                    for (int y = 0; y < _cachedH; y++)
                        Marshal.Copy(_cachedBgra, y * rowBytes, new IntPtr(dst + (long)y * data.Stride), rowBytes);
                }
            }
            finally
            {
                bmp.UnlockBits(data);
            }
            return bmp;
        }

        public void Reset()
        {
            lock (_sync)
            {
                CloseSession();
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                CloseSession();
                ReleaseStaging();
                _winrtDevice = null;
                if (_d3dContext != IntPtr.Zero) { try { Marshal.Release(_d3dContext); } catch { } _d3dContext = IntPtr.Zero; }
                if (_d3dDevice != IntPtr.Zero) { try { Marshal.Release(_d3dDevice); } catch { } _d3dDevice = IntPtr.Zero; }
                _d3dReady = false;
            }
        }
    }
}
