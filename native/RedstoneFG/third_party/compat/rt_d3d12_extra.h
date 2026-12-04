// rt_d3d12_extra.h - the two D3D12 "independent devices" interfaces that MinGW-w64 12's <d3d12.h> lacks.
//
// Written by hand for SPT-Redstone (ours, same licence as the rest of the source). Sources, all public documentation:
//   - method order and signatures: Microsoft's "D3D12 Independent Devices" spec,
//     https://microsoft.github.io/DirectX-Specs/d3d/IndependentDevices.html (ID3D12SDKConfiguration1, ID3D12DeviceFactory,
//     D3D12_DEVICE_FACTORY_FLAGS), cross-checked with the Microsoft-published Win32 API reference for the windows crate,
//     https://microsoft.github.io/windows-docs-rs/doc/windows/Win32/Graphics/Direct3D12/ (same order; it gives
//     ApplyToGlobalState an HRESULT return, which we follow; the slot is the same either way and we never call it).
//   - how to obtain them: learn.microsoft.com, D3D12GetInterface + ID3D12SDKConfiguration (CLSID_D3D12SDKConfiguration).
//   - interface IDs: Microsoft's reference pages do not print them; the values are the interfaces' public IIDs as quoted
//     in public search results (Wine's / newer MinGW-w64's d3d12 IDL carry the same numbers), and our 1.3.0 build with them
//     is bit-identical to the one built before this header existed. A GUID is an identifier, not code.
// MinGW's own <d3d12.h> supplies IUnknown, ID3D12SDKConfiguration, D3D_FEATURE_LEVEL and the CLSID_D3D12* values.
//
// Include <d3d12.h> first. One translation unit includes <initguid.h> before it so the IID_* constants get a definition.
// __CRT_UUID_DECL gives MinGW's __uuidof emulation the IIDs, so IID_PPV_ARGS works on these types.
// If a later MinGW-w64 declares the interfaces itself, its interface guards switch these copies off.
#pragma once
#include <d3d12.h>

#ifndef __ID3D12SDKConfiguration1_INTERFACE_DEFINED__
#define __ID3D12SDKConfiguration1_INTERFACE_DEFINED__

// {8AAF9303-AD25-48B9-9A57-D9C37E009D9F}
DEFINE_GUID(IID_ID3D12SDKConfiguration1, 0x8aaf9303, 0xad25, 0x48b9, 0x9a, 0x57, 0xd9, 0xc3, 0x7e, 0x00, 0x9d, 0x9f);

// Obtained with D3D12GetInterface(CLSID_D3D12SDKConfiguration, ...). Slots after the base: CreateDeviceFactory, FreeUnusedSDKs.
MIDL_INTERFACE("8aaf9303-ad25-48b9-9a57-d9c37e009d9f")
ID3D12SDKConfiguration1 : public ID3D12SDKConfiguration
{
    // Loads D3D12Core.dll of the given SDK version from sdkPath (absolute, ANSI, trailing backslash); riid = ID3D12DeviceFactory.
    virtual HRESULT STDMETHODCALLTYPE CreateDeviceFactory(UINT sdkVersion, LPCSTR sdkPath, REFIID riid, void** ppvFactory) = 0;
    // Unloads SDK runtimes no device or factory uses any more.
    virtual void STDMETHODCALLTYPE FreeUnusedSDKs() = 0;
};
#ifdef __CRT_UUID_DECL
__CRT_UUID_DECL(ID3D12SDKConfiguration1, 0x8aaf9303, 0xad25, 0x48b9, 0x9a, 0x57, 0xd9, 0xc3, 0x7e, 0x00, 0x9d, 0x9f)
#endif

#endif // __ID3D12SDKConfiguration1_INTERFACE_DEFINED__

#ifndef __ID3D12DeviceFactory_INTERFACE_DEFINED__
#define __ID3D12DeviceFactory_INTERFACE_DEFINED__

// Factory behaviour flags (SetFlags / GetFlags). We use the default, NONE: every device it creates is independent.
typedef enum D3D12_DEVICE_FACTORY_FLAGS {
    D3D12_DEVICE_FACTORY_FLAG_NONE                                         = 0,
    D3D12_DEVICE_FACTORY_FLAG_ALLOW_RETURNING_EXISTING_DEVICE              = 0x1,
    D3D12_DEVICE_FACTORY_FLAG_ALLOW_RETURNING_INCOMPATIBLE_EXISTING_DEVICE = 0x2,
    D3D12_DEVICE_FACTORY_FLAG_DISALLOW_STORING_NEW_DEVICE_AS_SINGLETON     = 0x4
} D3D12_DEVICE_FACTORY_FLAGS;

// {61F307D3-D34E-4E7C-8374-3BA4DE23CCCB}
DEFINE_GUID(IID_ID3D12DeviceFactory, 0x61f307d3, 0xd34e, 0x4e7c, 0x83, 0x74, 0x3b, 0xa4, 0xde, 0x23, 0xcc, 0xcb);

// Seven slots after IUnknown, in the documented order.
MIDL_INTERFACE("61f307d3-d34e-4e7c-8374-3ba4de23cccb")
ID3D12DeviceFactory : public IUnknown
{
    virtual HRESULT STDMETHODCALLTYPE InitializeFromGlobalState() = 0;
    virtual HRESULT STDMETHODCALLTYPE ApplyToGlobalState() = 0;
    virtual HRESULT STDMETHODCALLTYPE SetFlags(D3D12_DEVICE_FACTORY_FLAGS flags) = 0;
    virtual D3D12_DEVICE_FACTORY_FLAGS STDMETHODCALLTYPE GetFlags() = 0;
    // Per-factory configuration objects, e.g. CLSID_D3D12Debug -> ID3D12Debug, CLSID_D3D12DeviceRemovedExtendedData -> DRED settings.
    virtual HRESULT STDMETHODCALLTYPE GetConfigurationInterface(REFCLSID clsid, REFIID riid, void** ppv) = 0;
    virtual HRESULT STDMETHODCALLTYPE EnableExperimentalFeatures(UINT numFeatures, const IID* pIIDs, void* pConfigurationStructs,
                                                                 UINT* pConfigurationStructSizes) = 0;
    // Same contract as D3D12CreateDevice, but on this factory's runtime and settings.
    virtual HRESULT STDMETHODCALLTYPE CreateDevice(IUnknown* adapter, D3D_FEATURE_LEVEL featureLevel, REFIID riid, void** ppvDevice) = 0;
};
#ifdef __CRT_UUID_DECL
__CRT_UUID_DECL(ID3D12DeviceFactory, 0x61f307d3, 0xd34e, 0x4e7c, 0x83, 0x74, 0x3b, 0xa4, 0xde, 0x23, 0xcc, 0xcb)
#endif

#endif // __ID3D12DeviceFactory_INTERFACE_DEFINED__
