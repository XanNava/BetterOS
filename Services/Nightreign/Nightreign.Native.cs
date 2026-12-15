using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Alexander.Services.Nightreign;

// user32 and the few Direct3D 11 / DXGI calls the capture needs, made
// straight through the COM vtables (slot numbers from d3d11.h / dxgi.h /
// dxgi1_2.h): no package to restore, and no [ComImport] objects to keep a
// collectible Core from unloading.
[SupportedOSPlatform("windows")]
internal static unsafe class CaptureNative {
	public const int WaitTimeout = unchecked((int)0x887A0027);
	public const int NotFound = unchecked((int)0x887A0002);

	// DXGI_FORMAT values a duplicated desktop can have.
	public const int FormatRgba = 28, FormatRgbaSrgb = 29, FormatBgra = 87, FormatBgraSrgb = 91;

	public static readonly Guid Factory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
	public static readonly Guid Output1 = new("00cddea8-939b-4b83-a340-a685226666cc");
	public static readonly Guid Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

	[StructLayout(LayoutKind.Sequential)]
	public struct RECT {
		public int Left, Top, Right, Bottom;
	}

	[StructLayout(LayoutKind.Sequential)]
	public struct POINT {
		public int X, Y;
	}

	// DXGI_OUTPUT_DESC
	[StructLayout(LayoutKind.Sequential)]
	public struct OutputDesc {
		public fixed ushort DeviceName[32];
		public RECT DesktopCoordinates;
		public int AttachedToDesktop;
		public int Rotation;
		public IntPtr Monitor;
	}

	// D3D11_TEXTURE2D_DESC
	[StructLayout(LayoutKind.Sequential)]
	public struct TextureDesc {
		public uint Width, Height, MipLevels, ArraySize;
		public int Format;
		public uint SampleCount, SampleQuality;
		public int Usage;
		public uint BindFlags, CpuAccessFlags, MiscFlags;
	}

	// D3D11_BOX
	[StructLayout(LayoutKind.Sequential)]
	public struct Box {
		public uint Left, Top, Front, Right, Bottom, Back;
	}

	// D3D11_MAPPED_SUBRESOURCE
	[StructLayout(LayoutKind.Sequential)]
	public struct Mapped {
		public IntPtr Data;
		public uint RowPitch, DepthPitch;
	}

	// DXGI_OUTDUPL_FRAME_INFO is 48 bytes; nothing in it is read.
	[StructLayout(LayoutKind.Sequential, Size = 64)]
	public struct FrameInfo {
		public long LastPresentTime, LastMouseUpdateTime;
		public uint AccumulatedFrames;
	}

	[DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
	[DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
	[DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr hwnd, out RECT rect);
	[DllImport("user32.dll")] public static extern bool ClientToScreen(IntPtr hwnd, ref POINT point);
	[DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hwnd);
	[DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
	[DllImport("kernel32.dll")] public static extern bool Beep(uint frequency, uint milliseconds);

	[DllImport("dxgi.dll")]
	private static extern int CreateDXGIFactory1(Guid* riid, IntPtr* factory);

	[DllImport("d3d11.dll")]
	private static extern int D3D11CreateDevice(
		IntPtr adapter, int driverType, IntPtr software, uint flags,
		IntPtr featureLevels, uint featureLevelCount, uint sdkVersion,
		IntPtr* device, int* featureLevel, IntPtr* context);

	private static void** Table(IntPtr self) => *(void***)self;

	public static int CreateFactory(out IntPtr factory) {
		var iid = Factory1;
		IntPtr result;
		var hr = CreateDXGIFactory1(&iid, &result);
		factory = hr >= 0 ? result : IntPtr.Zero;
		return hr;
	}

	// Driver type "unknown" (0): the adapter given decides. SDK version 7.
	public static int CreateDevice(IntPtr adapter, out IntPtr device, out IntPtr context) {
		IntPtr createdDevice, createdContext;
		int level;
		var hr = D3D11CreateDevice(adapter, 0, IntPtr.Zero, 0, IntPtr.Zero, 0, 7, &createdDevice, &level, &createdContext);
		device = hr >= 0 ? createdDevice : IntPtr.Zero;
		context = hr >= 0 ? createdContext : IntPtr.Zero;
		return hr;
	}

	// IUnknown
	public static int QueryInterface(IntPtr self, Guid iid, out IntPtr result) {
		IntPtr found;
		var hr = ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)Table(self)[0])(self, &iid, &found);
		result = hr >= 0 ? found : IntPtr.Zero;
		return hr;
	}

	public static void Release(ref IntPtr self) {
		if (self != IntPtr.Zero) {
			((delegate* unmanaged[Stdcall]<IntPtr, uint>)Table(self)[2])(self);
			self = IntPtr.Zero;
		}
	}

	// IDXGIFactory::EnumAdapters (7), IDXGIAdapter::EnumOutputs (7)
	public static int Enumerate(IntPtr self, uint index, out IntPtr result) {
		IntPtr found;
		var hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Table(self)[7])(self, index, &found);
		result = hr >= 0 ? found : IntPtr.Zero;
		return hr;
	}

	// IDXGIOutput::GetDesc (7)
	public static int GetOutputDesc(IntPtr output, out OutputDesc desc) {
		OutputDesc read;
		var hr = ((delegate* unmanaged[Stdcall]<IntPtr, OutputDesc*, int>)Table(output)[7])(output, &read);
		desc = read;
		return hr;
	}

	// IDXGIOutput1::DuplicateOutput (22)
	public static int DuplicateOutput(IntPtr output1, IntPtr device, out IntPtr duplication) {
		IntPtr made;
		var hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)Table(output1)[22])(output1, device, &made);
		duplication = hr >= 0 ? made : IntPtr.Zero;
		return hr;
	}

	// IDXGIOutputDuplication::AcquireNextFrame (8)
	public static int AcquireNextFrame(IntPtr duplication, uint timeoutMilliseconds, out IntPtr resource) {
		FrameInfo info;
		IntPtr frame;
		var hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, FrameInfo*, IntPtr*, int>)Table(duplication)[8])(duplication, timeoutMilliseconds, &info, &frame);
		resource = hr >= 0 ? frame : IntPtr.Zero;
		return hr;
	}

	// IDXGIOutputDuplication::ReleaseFrame (14)
	public static int ReleaseFrame(IntPtr duplication) {
		return ((delegate* unmanaged[Stdcall]<IntPtr, int>)Table(duplication)[14])(duplication);
	}

	// ID3D11Texture2D::GetDesc (10)
	public static TextureDesc GetTextureDesc(IntPtr texture) {
		TextureDesc desc;
		((delegate* unmanaged[Stdcall]<IntPtr, TextureDesc*, void>)Table(texture)[10])(texture, &desc);
		return desc;
	}

	// ID3D11Device::CreateTexture2D (5)
	public static int CreateTexture(IntPtr device, TextureDesc desc, out IntPtr texture) {
		IntPtr made;
		var hr = ((delegate* unmanaged[Stdcall]<IntPtr, TextureDesc*, IntPtr, IntPtr*, int>)Table(device)[5])(device, &desc, IntPtr.Zero, &made);
		texture = hr >= 0 ? made : IntPtr.Zero;
		return hr;
	}

	// ID3D11DeviceContext::CopySubresourceRegion (46)
	public static void CopyRegion(IntPtr context, IntPtr destination, uint x, uint y, IntPtr source, Box box) {
		((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, uint, uint, IntPtr, uint, Box*, void>)Table(context)[46])(
			context, destination, 0, x, y, 0, source, 0, &box);
	}

	// ID3D11DeviceContext::Map (14), reading (D3D11_MAP_READ = 1)
	public static int Map(IntPtr context, IntPtr resource, out Mapped mapped) {
		Mapped result;
		var hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, int, uint, Mapped*, int>)Table(context)[14])(context, resource, 0, 1, 0, &result);
		mapped = result;
		return hr;
	}

	// ID3D11DeviceContext::Unmap (15)
	public static void Unmap(IntPtr context, IntPtr resource) {
		((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, void>)Table(context)[15])(context, resource, 0);
	}
}
