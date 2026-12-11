#ifndef ZUNE_NVIDIA_VIDEO_H
#define ZUNE_NVIDIA_VIDEO_H
/* C11, COBJMACROS. All calls occur on the existing render thread.
   Zero-initialize before first Init. Init borrows its arguments and retains
   owned references. Target is borrowed. Reset is idempotent. No lease ownership,
   CPU readback, global state, source/window policy, scaling or HDR processing. */
#include <windows.h>
#include <d3d11_1.h>
#include <dxgi.h>
#include <string.h>

typedef struct NvVideo {
 ID3D11Device* device;ID3D11DeviceContext* context;
 ID3D11VideoDevice* videoDevice;ID3D11VideoContext* videoContext;
 ID3D11VideoProcessorEnumerator* enumerator;ID3D11VideoProcessor* processor;
 ID3D11Texture2D* renderTarget;ID3D11Texture2D* input;ID3D11Texture2D* output;
 ID3D11VideoProcessorInputView* inputView;ID3D11VideoProcessorOutputView* outputView;
 UINT width,height,frame;BOOL enabled;
} NvVideo;

static void NvVideoReset(NvVideo* s) {
 if(!s)return;
 if(s->outputView)ID3D11VideoProcessorOutputView_Release(s->outputView);
 if(s->inputView)ID3D11VideoProcessorInputView_Release(s->inputView);
 if(s->processor)ID3D11VideoProcessor_Release(s->processor);
 if(s->enumerator)ID3D11VideoProcessorEnumerator_Release(s->enumerator);
 if(s->output)ID3D11Texture2D_Release(s->output);
 if(s->input)ID3D11Texture2D_Release(s->input);
 if(s->renderTarget)ID3D11Texture2D_Release(s->renderTarget);
 if(s->videoContext)ID3D11VideoContext_Release(s->videoContext);
 if(s->videoDevice)ID3D11VideoDevice_Release(s->videoDevice);
 if(s->context)ID3D11DeviceContext_Release(s->context);
 if(s->device)ID3D11Device_Release(s->device);
 memset(s,0,sizeof(*s));
}
static BOOL NvVideoSameDevice(ID3D11Device* a,ID3D11Device* b) {
 IUnknown *x=NULL,*y=NULL;BOOL same=FALSE;
 if(a&&b&&SUCCEEDED(ID3D11Device_QueryInterface(a,&IID_IUnknown,(void**)&x))&&SUCCEEDED(ID3D11Device_QueryInterface(b,&IID_IUnknown,(void**)&y)))same=x==y;
 if(y)IUnknown_Release(y);if(x)IUnknown_Release(x);return same;
}
static HRESULT NvVideoInit(NvVideo* s,ID3D11Device* device,ID3D11DeviceContext* context,UINT width,UINT height,UINT fpsN,UINT fpsD) {
 if(!s)return S_FALSE;NvVideoReset(s);
 if(!device||!context||!width||!height||!fpsN||!fpsD)return S_FALSE;
 IDXGIDevice* dxgi=NULL;IDXGIAdapter* adapter=NULL;ID3D11Device* owner=NULL;ID3D11VideoContext1* context1=NULL;
 DXGI_ADAPTER_DESC adapterDesc;memset(&adapterDesc,0,sizeof(adapterDesc));
 ID3D11DeviceContext_GetDevice(context,&owner);BOOL same=NvVideoSameDevice(device,owner);if(owner)ID3D11Device_Release(owner);if(!same)return S_FALSE;
 HRESULT hr=ID3D11Device_QueryInterface(device,&IID_IDXGIDevice,(void**)&dxgi);
 if(SUCCEEDED(hr))hr=IDXGIDevice_GetAdapter(dxgi,&adapter);
 if(SUCCEEDED(hr))hr=IDXGIAdapter_GetDesc(adapter,&adapterDesc);
 if(adapter)IDXGIAdapter_Release(adapter);if(dxgi)IDXGIDevice_Release(dxgi);
 if(FAILED(hr)||adapterDesc.VendorId!=0x10de)return S_FALSE;
 s->device=device;ID3D11Device_AddRef(device);s->context=context;ID3D11DeviceContext_AddRef(context);
 hr=ID3D11Device_QueryInterface(device,&IID_ID3D11VideoDevice,(void**)&s->videoDevice);if(FAILED(hr))goto unavailable;
 hr=ID3D11DeviceContext_QueryInterface(context,&IID_ID3D11VideoContext,(void**)&s->videoContext);if(FAILED(hr))goto unavailable;
 D3D11_VIDEO_PROCESSOR_CONTENT_DESC desc;memset(&desc,0,sizeof(desc));desc.InputFrameFormat=D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
 desc.InputWidth=desc.OutputWidth=width;desc.InputHeight=desc.OutputHeight=height;desc.InputFrameRate.Numerator=desc.OutputFrameRate.Numerator=fpsN;desc.InputFrameRate.Denominator=desc.OutputFrameRate.Denominator=fpsD;desc.Usage=D3D11_VIDEO_USAGE_PLAYBACK_NORMAL;
 hr=ID3D11VideoDevice_CreateVideoProcessorEnumerator(s->videoDevice,&desc,&s->enumerator);if(FAILED(hr))goto unavailable;
 UINT support=0;hr=ID3D11VideoProcessorEnumerator_CheckVideoProcessorFormat(s->enumerator,DXGI_FORMAT_B8G8R8A8_UNORM,&support);
 if(FAILED(hr)||(support&(D3D11_VIDEO_PROCESSOR_FORMAT_SUPPORT_INPUT|D3D11_VIDEO_PROCESSOR_FORMAT_SUPPORT_OUTPUT))!=(D3D11_VIDEO_PROCESSOR_FORMAT_SUPPORT_INPUT|D3D11_VIDEO_PROCESSOR_FORMAT_SUPPORT_OUTPUT))goto unavailable;
 hr=ID3D11VideoDevice_CreateVideoProcessor(s->videoDevice,s->enumerator,0,&s->processor);if(FAILED(hr))goto unavailable;
 D3D11_TEXTURE2D_DESC td;memset(&td,0,sizeof(td));td.Width=width;td.Height=height;td.MipLevels=td.ArraySize=1;td.Format=DXGI_FORMAT_B8G8R8A8_UNORM;td.SampleDesc.Count=1;td.Usage=D3D11_USAGE_DEFAULT;
 td.BindFlags=D3D11_BIND_RENDER_TARGET|D3D11_BIND_SHADER_RESOURCE;hr=ID3D11Device_CreateTexture2D(device,&td,NULL,&s->renderTarget);if(FAILED(hr))goto unavailable;
 td.BindFlags=0;hr=ID3D11Device_CreateTexture2D(device,&td,NULL,&s->input);if(FAILED(hr))goto unavailable;
 td.BindFlags=D3D11_BIND_RENDER_TARGET;hr=ID3D11Device_CreateTexture2D(device,&td,NULL,&s->output);if(FAILED(hr))goto unavailable;
 D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC iv;memset(&iv,0,sizeof(iv));iv.ViewDimension=D3D11_VPIV_DIMENSION_TEXTURE2D;
 hr=ID3D11VideoDevice_CreateVideoProcessorInputView(s->videoDevice,(ID3D11Resource*)s->input,s->enumerator,&iv,&s->inputView);if(FAILED(hr))goto unavailable;
 D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC ov;memset(&ov,0,sizeof(ov));ov.ViewDimension=D3D11_VPOV_DIMENSION_TEXTURE2D;
 hr=ID3D11VideoDevice_CreateVideoProcessorOutputView(s->videoDevice,(ID3D11Resource*)s->output,s->enumerator,&ov,&s->outputView);if(FAILED(hr))goto unavailable;
 RECT rect={0,0,(LONG)width,(LONG)height};
 ID3D11VideoContext_VideoProcessorSetStreamSourceRect(s->videoContext,s->processor,0,TRUE,&rect);
 ID3D11VideoContext_VideoProcessorSetStreamDestRect(s->videoContext,s->processor,0,TRUE,&rect);
 ID3D11VideoContext_VideoProcessorSetOutputTargetRect(s->videoContext,s->processor,TRUE,&rect);
 ID3D11VideoContext_VideoProcessorSetStreamFrameFormat(s->videoContext,s->processor,0,D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE);
 ID3D11VideoContext_VideoProcessorSetStreamAutoProcessingMode(s->videoContext,s->processor,0,FALSE);
 /* Matching RGB-full/709 on both sides preserves the existing BGRA contract;
    this does not change source metadata, tone mapping or request HDR. */
 if(SUCCEEDED(ID3D11VideoContext_QueryInterface(s->videoContext,&IID_ID3D11VideoContext1,(void**)&context1))) {
  ID3D11VideoContext1_VideoProcessorSetStreamColorSpace1(context1,s->processor,0,DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709);
  ID3D11VideoContext1_VideoProcessorSetOutputColorSpace1(context1,s->processor,DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709);ID3D11VideoContext1_Release(context1);context1=NULL;
 } else {
  D3D11_VIDEO_PROCESSOR_COLOR_SPACE rgb;memset(&rgb,0,sizeof(rgb));rgb.RGB_Range=0;rgb.YCbCr_Matrix=1;rgb.Nominal_Range=D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_0_255;
  ID3D11VideoContext_VideoProcessorSetStreamColorSpace(s->videoContext,s->processor,0,&rgb);ID3D11VideoContext_VideoProcessorSetOutputColorSpace(s->videoContext,s->processor,&rgb);
 }
 const GUID extension={0xd43ce1b3,0x1f4b,0x48ac,{0xba,0xee,0xc3,0xc2,0x53,0x75,0xe6,0xf7}};struct {UINT version,method,enable;} payload={1,2,1};
 hr=ID3D11VideoContext_VideoProcessorSetStreamExtension(s->videoContext,s->processor,0,&extension,sizeof(payload),&payload);if(hr!=S_OK)goto unavailable;
 s->width=width;s->height=height;s->enabled=TRUE;return S_OK;
 unavailable:if(context1)ID3D11VideoContext1_Release(context1);NvVideoReset(s);return S_FALSE;
}
static ID3D11Texture2D* NvVideoTarget(NvVideo* s) {return s&&s->enabled?s->renderTarget:NULL;}
static HRESULT NvVideoProcess(NvVideo* s,ID3D11Texture2D* destination) {
 if(!s||!s->enabled||!destination)return E_INVALIDARG;
 D3D11_TEXTURE2D_DESC desc;ID3D11Texture2D_GetDesc(destination,&desc);
 if(desc.Width!=s->width||desc.Height!=s->height||desc.Format!=DXGI_FORMAT_B8G8R8A8_UNORM||desc.SampleDesc.Count!=1||desc.MipLevels!=1||desc.ArraySize!=1)return E_INVALIDARG;
 ID3D11Device* owner=NULL;ID3D11Texture2D_GetDevice(destination,&owner);BOOL same=NvVideoSameDevice(s->device,owner);if(owner)ID3D11Device_Release(owner);if(!same)return E_INVALIDARG;
 HRESULT hr=ID3D11Device_GetDeviceRemovedReason(s->device);if(FAILED(hr))return hr;
 ID3D11DeviceContext_CopyResource(s->context,(ID3D11Resource*)s->input,(ID3D11Resource*)s->renderTarget);
 D3D11_VIDEO_PROCESSOR_STREAM stream;memset(&stream,0,sizeof(stream));stream.Enable=TRUE;stream.pInputSurface=s->inputView;stream.InputFrameOrField=s->frame++;
 hr=ID3D11VideoContext_VideoProcessorBlt(s->videoContext,s->processor,s->outputView,stream.InputFrameOrField,1,&stream);if(hr!=S_OK)return FAILED(hr)?hr:E_FAIL;
 hr=ID3D11Device_GetDeviceRemovedReason(s->device);if(FAILED(hr))return hr;
 ID3D11DeviceContext_CopyResource(s->context,(ID3D11Resource*)destination,(ID3D11Resource*)s->output);
 return ID3D11Device_GetDeviceRemovedReason(s->device);
}
#endif
