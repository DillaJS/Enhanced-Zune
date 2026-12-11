/* Full libmpv owns decoding/audio/control/timing; original ZunePresenter owns Iris. */
#define COBJMACROS
#define ZUNE_MPV_IMPLEMENTATION
#include "ZuneMpvBackend.h"
#include "ZuneTracks.h"
#include "../NativeAdapter/OriginalEvrSink.h"
#include <mpv/client.h>
#include <mpv/render.h>
#include <mpv/render_d3d11.h>
#include <stddef.h>
#include <stdlib.h>
#include <stdio.h>
#include <string.h>
#include <wchar.h>
#include <math.h>
#include "ZuneNvidiaVideo.h"
#include "VideoVolume.h"
#include "VideoAudioEffects.h"
#include "VideoPlaybackAdjustments.h"
#include "VideoAdjustmentStore.h"

_Static_assert(sizeof(ZuneMpvSnapshot)==64,"snapshot ABI");
_Static_assert(sizeof(mpv_render_param)==16,"render parameter ABI");
_Static_assert(sizeof(mpv_d3d11_init_params)==8,"D3D11 device ABI");
_Static_assert(sizeof(mpv_d3d11_fbo)==8,"D3D11 target ABI");
_Static_assert(sizeof(OriginalEvrSinkLease)==24,"original-EVR input lease ABI");
_Static_assert(sizeof(OriginalEvrSinkStatus)==64,"original-EVR status ABI");
_Static_assert(sizeof(ZuneMpvVideoPreferencesV1)==272,"preferences ABI");

#define CLOSED 6u
#define FAULT 5u
#define DETACH_REQUEST ZMP_DETACH_REQUEST
#define HR_TIMEOUT HRESULT_FROM_WIN32(WAIT_TIMEOUT)
typedef struct Backend Backend;
struct Backend {
 Backend* next;uintptr_t id;DWORD owner;int32_t cookie;
 SRWLOCK dataLock;CRITICAL_SECTION coreLock;
 mpv_handle* core;mpv_render_context* render;
 HANDLE thread,wake,ready;OriginalEvrSinkHandle surface;
 ID3D11Device* device;ID3D11DeviceContext* context;
 volatile LONG closing,explicitClose,cleanupSucceeded,renderReady,renderFinished,callbacks,retirementRetry;
 HRESULT readyResult;ZuneMpvSnapshot snap;
 uint32_t requestedW,requestedH,fpsN,fpsD,poolW,poolH;
 uint64_t commandId,latestTrackReply;uint32_t trackPending;HRESULT trackError;int loaded,opened,stopped,eof;
 int64_t frameCount;volatile LONG64 closeAt;
 uint64_t creditTimeouts,skippedFrames;ULONGLONG lastProgressLog;
 double subtitleScaleDefault;
 int nvidiaSupport;
 wchar_t adjustmentFileId[ADJUSTMENT_ID_CHARS];
 double currentAspect;
 VideoAspectState adjustedAspect;
 VideoAudioEffectsState audioEffects;
 NvVideo nvidia;
};
static SRWLOCK registryLock=SRWLOCK_INIT,logLock=SRWLOCK_INIT;
static Backend* registry;static volatile LONG64 nextId;static HMODULE pinnedModule;
static HANDLE logFile=INVALID_HANDLE_VALUE;static uint32_t logBytes;

static void WriteLogLine(const char* line,int n,size_t capacity){
 if(n<=0||(size_t)n>=capacity)return;
 AcquireSRWLockExclusive(&logLock);
 if(logFile!=INVALID_HANDLE_VALUE&&logBytes+(uint32_t)n<=262144){DWORD wrote=0;if(WriteFile(logFile,line,(DWORD)n,&wrote,NULL))logBytes+=wrote;}
 ReleaseSRWLockExclusive(&logLock);
}
static void Log(Backend* b,const char* stage,HRESULT hr,int64_t value){
 char line[512];SYSTEMTIME t;GetSystemTime(&t);
 int n=snprintf(line,sizeof(line),"{\"utc\":\"%04u-%02u-%02uT%02u:%02u:%02u.%03uZ\",\"id\":%llu,\"stage\":\"%s\",\"hr\":\"%08lX\",\"value\":%lld}\r\n",t.wYear,t.wMonth,t.wDay,t.wHour,t.wMinute,t.wSecond,t.wMilliseconds,(unsigned long long)(b?b->id:0),stage,(unsigned long)(uint32_t)hr,(long long)value);
 WriteLogLine(line,n,sizeof(line));
}
static void LogProgress(Backend* p,const char* stage,HRESULT hr,const OriginalEvrSinkStatus* s){
 char line[768];
 int n=snprintf(line,sizeof(line),"{\"id\":%llu,\"stage\":\"%s\",\"hr\":\"%08lX\",\"published\":%lld,\"skipped\":%llu,\"phase\":%u,\"free\":%u,\"reserved\":%u,\"queued\":%u,\"delivering\":%u,\"outstandingSamples\":%u,\"submitted\":%u,\"returned\":%u,\"sinkError\":\"%08X\"}\r\n",(unsigned long long)p->id,stage,(unsigned long)(uint32_t)hr,(long long)p->frameCount,(unsigned long long)p->skippedFrames,s->phase,s->freeCount,s->reservedCount,s->queuedCount,s->deliveringCount,s->outstandingSamples,s->submitted,s->returned,(uint32_t)s->lastHRESULT);
 WriteLogLine(line,n,sizeof(line));p->lastProgressLog=GetTickCount64();
}
static HRESULT SurfaceStatus(Backend* p,OriginalEvrSinkStatus* s){memset(s,0,sizeof(*s));s->cbSize=sizeof(*s);s->version=1;return OriginalEvrSink_GetStatus(p->surface,s);}
static void TryOpenLog(void){
 wchar_t directory[MAX_PATH];
 DWORD length=GetEnvironmentVariableW(L"ENHANCED_ZUNE_VIDEO_LOG_DIR",directory,MAX_PATH);
 if(length<3||length>=MAX_PATH||directory[1]!=L':'||(directory[2]!=L'\\'&&directory[2]!=L'/'))return;
 AcquireSRWLockExclusive(&logLock);
 if(logFile==INVALID_HANDLE_VALUE){
  wchar_t name[MAX_PATH];
  int count=_snwprintf(name,MAX_PATH,L"%ls\\ZuneMpvBackend-%lu-%llu.jsonl",directory,GetCurrentProcessId(),(unsigned long long)GetTickCount64());
  if(count>0&&count<MAX_PATH)logFile=CreateFileW(name,GENERIC_WRITE,FILE_SHARE_READ|FILE_SHARE_WRITE,NULL,CREATE_NEW,FILE_ATTRIBUTE_NORMAL,NULL);
 }
 ReleaseSRWLockExclusive(&logLock);
}
static HRESULT Scope(void){
 wchar_t path[MAX_PATH];DWORD n=GetModuleFileNameW(NULL,path,MAX_PATH);
 if(!n||n>=MAX_PATH)return E_ACCESSDENIED;
 if(_wcsicmp(path,L"C:\\Program Files\\Zune\\Zune.exe"))return E_ACCESSDENIED;
 if(mpv_client_api_version()!=MPV_MAKE_VERSION(2,6))return HRESULT_FROM_WIN32(ERROR_REVISION_MISMATCH);
 if(!pinnedModule&&!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS|GET_MODULE_HANDLE_EX_FLAG_PIN,(const wchar_t*)(uintptr_t)&ZuneMpv_Create,&pinnedModule))return HRESULT_FROM_WIN32(GetLastError());
 // Diagnostic output must never decide whether playback can start.
 TryOpenLog();
 return S_OK;
}
static HRESULT Lookup(uintptr_t id,Backend** output){
 if(!id||!output)return E_INVALIDARG;*output=NULL;AcquireSRWLockShared(&registryLock);
 for(Backend* p=registry;p;p=p->next)if(p->id==id){*output=p;break;}
 ReleaseSRWLockShared(&registryLock);if(!*output)return E_INVALIDARG;
 return (*output)->owner==GetCurrentThreadId()?S_OK:RPC_E_WRONG_THREAD;
}
static HRESULT MpvResult(int error){return error>=0?S_OK:MAKE_HRESULT(SEVERITY_ERROR,FACILITY_ITF,(uint16_t)(0x700+(-error&255)));}
static void Error(Backend* p,const char* stage,HRESULT hr){if(SUCCEEDED(hr))hr=E_FAIL;AcquireSRWLockExclusive(&p->dataLock);p->snap.error=hr;p->snap.state=FAULT;ReleaseSRWLockExclusive(&p->dataLock);Log(p,stage,hr,0);}
static void UpdateWake(void* opaque){Backend* p=(Backend*)opaque;InterlockedIncrement(&p->callbacks);SetEvent(p->wake);InterlockedDecrement(&p->callbacks);}
static LONG RequestClose(Backend* p){InterlockedCompareExchange64(&p->closeAt,(LONG64)GetTickCount64(),0);LONG old=InterlockedExchange(&p->closing,1);SetEvent(p->wake);return old;}
static int IsTimeout(HRESULT hr){return hr==HR_TIMEOUT||hr==HRESULT_FROM_WIN32(ERROR_TIMEOUT);}
static int64_t Ticks(double seconds){if(!isfinite(seconds)||seconds<0)return -1;if(seconds>922337203685.0)return INT64_MAX;return (int64_t)(seconds*10000000.0+0.5);}
static char* Utf8(const wchar_t* value){if(!value)return NULL;size_t length=wcsnlen(value,32768);if(!length||length>=32768)return NULL;int n=WideCharToMultiByte(CP_UTF8,WC_ERR_INVALID_CHARS,value,-1,NULL,0,NULL,NULL);if(n<=1||n>131072)return NULL;char* text=(char*)malloc((size_t)n);if(!text)return NULL;if(!WideCharToMultiByte(CP_UTF8,WC_ERR_INVALID_CHARS,value,-1,text,n,NULL,NULL)){free(text);return NULL;}return text;}
static void Seconds(char* out,size_t bytes,int64_t ticks){snprintf(out,bytes,"%lld.%07lld",(long long)(ticks/10000000),(long long)(ticks%10000000));}

/* Snapshot the committed opt-in once for each newly opened video. Missing,
   malformed or unreadable preferences retain the normal rendering path. */
static int NvidiaSupportPreference(void){
 HKEY key=NULL;DWORD value=0,type=0,size=sizeof(value);
 LONG rc=RegOpenKeyExW(HKEY_CURRENT_USER,L"Software\\EnhancedZune\\VideoPreferences",0,KEY_QUERY_VALUE,&key);
 if(rc!=ERROR_SUCCESS)return 0;
 rc=RegQueryValueExW(key,L"NvidiaSuperResolutionSupport",NULL,&type,(BYTE*)&value,&size);RegCloseKey(key);
 return rc==ERROR_SUCCESS&&type==REG_DWORD&&size==sizeof(value)&&value==1;
}

static HRESULT StartPool(Backend* p){
 uint32_t w,h,n,d;AcquireSRWLockShared(&p->dataLock);w=p->requestedW;h=p->requestedH;n=p->fpsN;d=p->fpsD;ReleaseSRWLockShared(&p->dataLock);
 if(!w||!h)return S_FALSE;
 HRESULT hr=OriginalEvrSink_Configure(p->surface,w,h,n,d);
 if(hr==S_OK){
  p->poolW=w;p->poolH=h;Log(p,"original_evr_input_configured",hr,((int64_t)w<<32)|h);
  if(p->nvidiaSupport){
   HRESULT support=NvVideoInit(&p->nvidia,p->device,p->context,w,h,n,d);
   Log(p,support==S_OK?"nvidia_support_connected":"nvidia_support_unavailable",support,((int64_t)w<<32)|h);
  }
 }
 return hr;
}
static HRESULT Publish(Backend* p,int* slotWaitTimeout,OriginalEvrSinkStatus* status){
 *slotWaitTimeout=0;OriginalEvrSinkLease token={sizeof(token),1,0,0,0};ID3D11Texture2D* texture=NULL;
 HRESULT hr=OriginalEvrSink_Acquire(p->surface,40,&token,&texture);
 if(hr!=S_OK){
  if(texture)ID3D11Texture2D_Release(texture);
  if(IsTimeout(hr)){
   HRESULT state=SurfaceStatus(p,status);if(FAILED(state))return state;
   // Skip only an ordinary input-buffer wait. Never hide GPU or delivery faults.
   if(status->phase==OES_RUNNING&&!status->deviceLost&&status->lastHRESULT>=0)*slotWaitTimeout=1;
  }
  return FAILED(hr)?hr:E_UNEXPECTED;
 }
 if(!texture){OriginalEvrSink_Cancel(p->surface,&token,1000);return E_UNEXPECTED;}
 if(InterlockedCompareExchange(&p->closing,0,0)){
  ID3D11Texture2D_Release(texture);hr=OriginalEvrSink_Cancel(p->surface,&token,1000);return FAILED(hr)?hr:S_FALSE;
 }
 ID3D11Texture2D* enhancementTarget=NvVideoTarget(&p->nvidia);
 mpv_d3d11_fbo fbo={enhancementTarget?enhancementTarget:texture};mpv_render_param params[]={{MPV_RENDER_PARAM_D3D11_FBO,&fbo},{MPV_RENDER_PARAM_INVALID,NULL}};
 int rc=mpv_render_context_render(p->render,params);
 if(rc>=0&&enhancementTarget){
  HRESULT processing=NvVideoProcess(&p->nvidia,texture);
  if(processing!=S_OK){
   if(processing==DXGI_ERROR_DEVICE_REMOVED||processing==DXGI_ERROR_DEVICE_RESET||processing==DXGI_ERROR_DEVICE_HUNG||processing==DXGI_ERROR_DRIVER_INTERNAL_ERROR){
    ID3D11Texture2D_Release(texture);HRESULT cancel=OriginalEvrSink_Cancel(p->surface,&token,1000);return FAILED(cancel)?cancel:processing;
   }
   /* Never submit a lease that enhancement failed to populate. Re-render the
      ordinary frame into that same lease, and leave enhancement off for the
      remainder of this video. No core reload, seek or preference mutation. */
   Log(p,"nvidia_support_normal_fallback",processing,p->frameCount);NvVideoReset(&p->nvidia);
   fbo.tex=texture;rc=mpv_render_context_render(p->render,params);
  }else if(p->frameCount<2||p->frameCount%120==0)Log(p,"nvidia_video_processor_frame",S_OK,p->frameCount);
 }
 ID3D11Texture2D_Release(texture);
 if(rc<0){HRESULT cancel=OriginalEvrSink_Cancel(p->surface,&token,1000);return FAILED(cancel)?cancel:MpvResult(rc);}
 // No new PTS/QPC scheduler: this delivery mode remains gated on qualification.
 hr=OriginalEvrSink_SubmitUntimed(p->surface,&token,1000);
 if(hr==S_OK){++p->frameCount;if(p->frameCount<=2||p->frameCount%120==0)Log(p,"original_evr_input_submitted",hr,p->frameCount);}
 return hr;
}
static HRESULT Retire(Backend* p){
 /* No normal/core API while a render context exists. Only after it is freed
    may this now-teardown thread terminate the core, keeping UI polling free. */
 if(p->render){mpv_render_context_set_update_callback(p->render,NULL,NULL);mpv_render_context_free(p->render);p->render=NULL;}
 NvVideoReset(&p->nvidia);
 if(p->context){ID3D11DeviceContext_Release(p->context);p->context=NULL;}
 if(p->device){ID3D11Device_Release(p->device);p->device=NULL;}
 HRESULT hr=S_OK;
 if(p->surface){
  hr=OriginalEvrSink_BeginStop(p->surface);
  if(SUCCEEDED(hr)){
   AcquireSRWLockExclusive(&p->dataLock);p->snap.reserved|=DETACH_REQUEST;ReleaseSRWLockExclusive(&p->dataLock);Log(p,"detach_requested",hr,0);
   /* The renderer is gone, so terminate the playback core before waiting for
      UI/native detachment. This stops video audio without a UI-thread wait. */
   EnterCriticalSection(&p->coreLock);if(p->core){mpv_terminate_destroy(p->core);p->core=NULL;}LeaveCriticalSection(&p->coreLock);
   uint64_t attempts=0;ULONGLONG lastRetryLog=0;
   for(;;){
    hr=OriginalEvrSink_FinishStop(p->surface,1000);if(SUCCEEDED(hr))break;
    if(!IsTimeout(hr))break;
    OriginalEvrSinkStatus status;HRESULT state=SurfaceStatus(p,&status);
    if(FAILED(state)){hr=state;break;}
    // Retry ONLY the real external-owner/callback detach wait. A failed GPU
    // completion marks lastHRESULT negative and must stay retained/faulted.
    if(status.phase!=OES_STOPPING||status.deviceLost||status.lastHRESULT<0)break;
    InterlockedExchange(&p->retirementRetry,1);++attempts;
    if(attempts<=2||GetTickCount64()-lastRetryLog>=5000){LogProgress(p,"retirement_owner_pending_retry",hr,&status);lastRetryLog=GetTickCount64();}
    // Keep the original writer MTA and every native reference alive. Each
    // attempt is bounded; the backoff may be woken by a later explicit Close.
    WaitForSingleObject(p->wake,250);
   }
   InterlockedExchange(&p->retirementRetry,0);
   if(SUCCEEDED(hr)){
    if(p->context){ID3D11DeviceContext_Release(p->context);p->context=NULL;}
    if(p->device){ID3D11Device_Release(p->device);p->device=NULL;}
    hr=OriginalEvrSink_Destroy(p->surface);if(SUCCEEDED(hr))p->surface=0;
   }
  }
 }
 if(SUCCEEDED(hr)){
  if(p->context){ID3D11DeviceContext_Release(p->context);p->context=NULL;}
  if(p->device){ID3D11Device_Release(p->device);p->device=NULL;}
 } /* On uncertain native cleanup retain writer/device references as well. */
 EnterCriticalSection(&p->coreLock);if(p->core){mpv_terminate_destroy(p->core);p->core=NULL;}LeaveCriticalSection(&p->coreLock);
 return hr;
}
static DWORD WINAPI RenderThread(void* opaque){
 Backend* p=(Backend*)opaque;HRESULT com=CoInitializeEx(NULL,COINIT_MULTITHREADED),hr=com;
 if(SUCCEEDED(hr)){
  hr=OriginalEvrSink_Create(p->cookie,&p->surface);
  if(SUCCEEDED(hr))hr=OriginalEvrSink_GetWriter11(p->surface,&p->device,&p->context);
  if(SUCCEEDED(hr)){
   mpv_d3d11_init_params device={p->device};char api[]=MPV_RENDER_API_TYPE_D3D11;
   mpv_render_param params[]={{MPV_RENDER_PARAM_API_TYPE,api},{MPV_RENDER_PARAM_D3D11_INIT_PARAMS,&device},{MPV_RENDER_PARAM_INVALID,NULL}};
   hr=MpvResult(mpv_render_context_create(&p->render,p->core,params));
   if(SUCCEEDED(hr))mpv_render_context_set_update_callback(p->render,UpdateWake,p);
  }
 }
 p->readyResult=hr;InterlockedExchange(&p->renderReady,SUCCEEDED(hr)?1:-1);SetEvent(p->ready);Log(p,"render_ready",hr,0);
 int pending=0,haveFrame=0,initial=2,redrawAfterSkip=0;
 if(FAILED(hr)){Error(p,"render_create_error",hr);RequestClose(p);}
 while(!InterlockedCompareExchange(&p->closing,0,0)){
  WaitForSingleObject(p->wake,20);
  if(InterlockedCompareExchange(&p->closing,0,0))break;
  uint64_t flags=mpv_render_context_update(p->render);if(flags&MPV_RENDER_UPDATE_FRAME){pending=1;haveFrame=1;}
  if(!p->poolW){hr=StartPool(p);if(FAILED(hr)){Error(p,"pool_error",hr);break;}}
  if(p->poolW&&haveFrame&&(pending||initial>0||redrawAfterSkip)){
   int slotWait=0;OriginalEvrSinkStatus status;hr=Publish(p,&slotWait,&status);
   if(slotWait){
    ++p->creditTimeouts;
    if(InterlockedCompareExchange(&p->closing,0,0))break;
    if(pending){
     // Consume the pending libmpv frame without any target/leased-texture write.
     // The documented skip path preserves libmpv's normal blocking timing.
     int skip=1;mpv_render_param params[]={{MPV_RENDER_PARAM_SKIP_RENDERING,&skip},{MPV_RENDER_PARAM_INVALID,NULL}};
     hr=MpvResult(mpv_render_context_render(p->render,params));
     if(FAILED(hr)){Error(p,"skip_render_error",hr);break;}
     ++p->skippedFrames;pending=0;redrawAfterSkip=1;
    }
    if(p->creditTimeouts<=2||GetTickCount64()-p->lastProgressLog>=2000)LogProgress(p,"native_slot_wait_mpv_serviced",S_FALSE,&status);
    continue;
   }
   if(FAILED(hr)){Error(p,"render_publish_error",hr);break;}
   if(hr==S_OK){
    pending=0;redrawAfterSkip=0;if(initial>0){--initial;if(initial)SetEvent(p->wake);}
    if(p->frameCount<=2||p->frameCount%120==0){HRESULT state=SurfaceStatus(p,&status);if(SUCCEEDED(state))LogProgress(p,"native_publish_progress",S_OK,&status);}
   }
  }
  if(p->surface){OriginalEvrSinkStatus status={0};status.cbSize=sizeof(status);status.version=1;hr=OriginalEvrSink_GetStatus(p->surface,&status);if(FAILED(hr)||status.deviceLost||status.phase==OES_FAULT){if(SUCCEEDED(hr))hr=status.lastHRESULT<0?status.lastHRESULT:E_FAIL;Error(p,"native_device_or_session_error",hr);break;}}
 }
 RequestClose(p);hr=Retire(p);
 if(FAILED(hr))Error(p,"retirement_error_retained",hr);
 else {InterlockedExchange(&p->cleanupSucceeded,1);AcquireSRWLockExclusive(&p->dataLock);if(p->snap.error==HR_TIMEOUT)p->snap.error=S_OK;p->snap.state=p->snap.error<0&&!InterlockedCompareExchange(&p->explicitClose,0,0)?FAULT:CLOSED;p->snap.canSeek=0;ReleaseSRWLockExclusive(&p->dataLock);Log(p,"cleanup_complete",S_OK,p->frameCount);}
 if(SUCCEEDED(com))CoUninitialize();InterlockedExchange(&p->renderFinished,1);return 0;
}
static int Option(Backend* p,const char* name,const char* value){int rc=mpv_set_option_string(p->core,name,value);if(rc<0)Log(p,name,MpvResult(rc),rc);return rc;}
HRESULT WINAPI ZuneMpv_Create(int32_t cookie,uintptr_t* output){
 if(!output)return E_POINTER;*output=0;if(cookie<=0)return E_INVALIDARG;HRESULT hr=Scope();if(FAILED(hr))return hr;
 Backend* p=(Backend*)calloc(1,sizeof(*p));if(!p)return E_OUTOFMEMORY;p->owner=GetCurrentThreadId();p->cookie=cookie;InitializeSRWLock(&p->dataLock);InitializeCriticalSection(&p->coreLock);p->snap.cbSize=64;p->snap.version=1;p->snap.generation=1;p->snap.state=0;p->snap.volume=40;p->fpsN=30;p->fpsD=1;p->nvidiaSupport=NvidiaSupportPreference();
 p->wake=CreateEventW(NULL,FALSE,FALSE,NULL);p->ready=CreateEventW(NULL,TRUE,FALSE,NULL);p->core=mpv_create();
 if(!p->wake||!p->ready||!p->core){hr=E_OUTOFMEMORY;goto fail_before_thread;}
 const char* options[][2]={{"config","no"},{"load-scripts","no"},{"terminal","no"},{"input-default-bindings","no"},{"input-vo-keyboard","no"},{"input-cursor","no"},{"osc","no"},{"vo","libmpv"},{"idle","yes"},{"keep-open","yes"},{"pause","yes"},{"video-sync","audio"},{"hwdec","auto"},{"volume-max","200"}};
 for(size_t i=0;i<sizeof(options)/sizeof(options[0]);i++){int rc=Option(p,options[i][0],options[i][1]);if(rc<0){hr=MpvResult(rc);goto fail_before_thread;}}
 hr=MpvResult(mpv_initialize(p->core));if(FAILED(hr))goto fail_before_thread;
 p->id=(uintptr_t)InterlockedIncrement64(&nextId);if(!p->id){hr=E_FAIL;goto fail_before_thread;}
 Log(p,"nvidia_support_preference",S_OK,p->nvidiaSupport);
 AcquireSRWLockExclusive(&registryLock);p->next=registry;registry=p;ReleaseSRWLockExclusive(&registryLock);*output=p->id;
 p->thread=CreateThread(NULL,0,RenderThread,p,0,NULL);
 if(!p->thread){hr=HRESULT_FROM_WIN32(GetLastError());Error(p,"create_thread_error",hr);EnterCriticalSection(&p->coreLock);mpv_terminate_destroy(p->core);p->core=NULL;LeaveCriticalSection(&p->coreLock);p->snap.state=CLOSED;InterlockedExchange(&p->renderFinished,1);return hr;}
 DWORD wait=WaitForSingleObject(p->ready,7000);hr=wait==WAIT_OBJECT_0?p->readyResult:HR_TIMEOUT;
 if(FAILED(hr)){Error(p,"create_ready_error",hr);RequestClose(p);}return hr;
fail_before_thread:
 if(p->core)mpv_terminate_destroy(p->core);if(p->wake)CloseHandle(p->wake);if(p->ready)CloseHandle(p->ready);DeleteCriticalSection(&p->coreLock);free(p);return hr;
}
HRESULT WINAPI ZuneMpv_Open(uintptr_t handle,const wchar_t* path,int64_t start,int32_t volume,int32_t muted){
 Backend* p;HRESULT hr=Lookup(handle,&p);if(FAILED(hr))return hr;if(start<0||volume<0||volume>VideoVolumeMaximum()||(muted!=0&&muted!=1))return E_INVALIDARG;
 if(InterlockedCompareExchange(&p->closing,0,0)||InterlockedCompareExchange(&p->renderReady,0,0)!=1||p->opened)return HRESULT_FROM_WIN32(ERROR_INVALID_STATE);
 char* text=Utf8(path);if(!text)return E_INVALIDARG;char time[64],opts[128];Seconds(time,sizeof(time),start);snprintf(opts,sizeof(opts),"pause=yes,start=%s",time);
 VideoAdjustmentRecord remembered={0};
 AdjustmentFileId(path,p->adjustmentFileId);
 int restore=ReadVideoAdjustments(VideoAdjustmentProfile(p->adjustmentFileId),&remembered);
 EnterCriticalSection(&p->coreLock);double gain=VideoVolumeToMpv(volume);int mute=muted,pause=1;int rc=(!p->core||InterlockedCompareExchange(&p->closing,0,0))?MPV_ERROR_UNINITIALIZED:mpv_set_property(p->core,"volume",MPV_FORMAT_DOUBLE,&gain);if(rc>=0)rc=mpv_set_property(p->core,"mute",MPV_FORMAT_FLAG,&mute);if(rc>=0)rc=mpv_set_property(p->core,"pause",MPV_FORMAT_FLAG,&pause);
 /* Size owns magnification. Keep the historical zoom slot in the profile
    format while ensuring old saved zoom cannot crop a new video. */
 if(rc>=0){
  const double neutral=0;
  double actual;
  VideoAdjustment(p->core,ZMP_ZOOM,&neutral,&actual);
 }
 if(rc>=0&&restore){
  for(uint32_t control=ZMP_BRIGHTNESS;control<=ZMP_SUBTITLE_DELAY_MS;control++){
   if(control==ZMP_ZOOM)continue;
   double value=remembered.values[control-1];
   if(control==ZMP_ASPECT)p->adjustedAspect.restore=value;
   else if(value!=0){double actual;VideoAdjustment(p->core,control,&value,&actual);}
  }
 }
 if(rc>=0){const char* args[]={"loadfile",text,"replace","-1",opts,NULL};rc=mpv_command_async(p->core,++p->commandId,args);}LeaveCriticalSection(&p->coreLock);free(text);hr=MpvResult(rc);
 if(SUCCEEDED(hr)){p->opened=1;p->loaded=0;p->stopped=0;p->eof=0;AcquireSRWLockExclusive(&p->dataLock);++p->snap.generation;p->snap.state=0;p->snap.position=start;p->snap.volume=volume;p->snap.muted=muted;ReleaseSRWLockExclusive(&p->dataLock);}else Error(p,"open_command_error",hr);Log(p,"open",hr,start);return hr;
}
static HRESULT TrackCommand(Backend* p,uint32_t op,int64_t value){
 HRESULT hr=S_FALSE;if(!TryEnterCriticalSection(&p->coreLock))return S_FALSE;
 if(p->core&&p->loaded&&!InterlockedCompareExchange(&p->closing,0,0)&&p->trackPending<16&&ZmpValidTrack(p->core,op==7?ZMP_AUDIO:ZMP_SUBTITLE,value)){
  uint64_t request=(++p->commandId)|ZMP_TRACK_REPLY;int rc=ZmpQueueTrack(p->core,op==7?ZMP_AUDIO:ZMP_SUBTITLE,value,request);
  p->trackError=MpvResult(rc);if(rc>=0){p->latestTrackReply=request;++p->trackPending;hr=S_OK;}else Log(p,"track_enqueue_failed",p->trackError,value);
 }else{p->trackError=HRESULT_FROM_WIN32(ERROR_NOT_FOUND);p->latestTrackReply=(++p->commandId)|ZMP_TRACK_REPLY;Log(p,"track_selection_rejected",p->trackError,value);}
 LeaveCriticalSection(&p->coreLock);Log(p,op==7?"select_audio":"select_subtitle",hr,value);return hr;
}
HRESULT WINAPI ZuneMpv_Command(uintptr_t handle,uint32_t op,int64_t value){
 Backend* p;HRESULT hr=Lookup(handle,&p);if(FAILED(hr))return hr;if(InterlockedCompareExchange(&p->closing,0,0))return HRESULT_FROM_WIN32(ERROR_INVALID_STATE);
 if(op<1||op>8||(op==7&&value<=0)||(op==8&&value<0)||(op==ZMP_SEEK_ABSOLUTE&&value<0)||(op==ZMP_VOLUME&&(value<0||value>VideoVolumeMaximum()))||(op==ZMP_MUTE&&value!=0&&value!=1))return E_INVALIDARG;
 if(op==7||op==8)return TrackCommand(p,op,value);
 EnterCriticalSection(&p->coreLock);int rc=MPV_ERROR_UNINITIALIZED;
 if(p->core){
  if(op==ZMP_PLAY||op==ZMP_PAUSE){int pause=op==ZMP_PAUSE;rc=mpv_set_property_async(p->core,++p->commandId,"pause",MPV_FORMAT_FLAG,&pause);}
  else if(op==ZMP_STOP){const char* args[]={"stop",NULL};rc=mpv_command_async(p->core,++p->commandId,args);}
  else if(op==ZMP_SEEK_ABSOLUTE){char time[64];Seconds(time,sizeof(time),value);const char* args[]={"seek",time,"absolute+exact",NULL};rc=mpv_command_async(p->core,++p->commandId,args);}
  else if(op==ZMP_VOLUME){double gain=VideoVolumeToMpv((int32_t)value);rc=mpv_set_property_async(p->core,++p->commandId,"volume",MPV_FORMAT_DOUBLE,&gain);}
  else {int mute=(int)value;rc=mpv_set_property_async(p->core,++p->commandId,"mute",MPV_FORMAT_FLAG,&mute);}
 }
 LeaveCriticalSection(&p->coreLock);hr=MpvResult(rc);if(SUCCEEDED(hr)&&op==ZMP_SEEK_ABSOLUTE){p->eof=0;AcquireSRWLockExclusive(&p->dataLock);++p->snap.generation;ReleaseSRWLockExclusive(&p->dataLock);}if(FAILED(hr))Error(p,"command_error",hr);Log(p,"command",hr,op);return hr;
}
static int GetFlag(mpv_handle* core,const char* name,int fallback){int value=0;return mpv_get_property(core,name,MPV_FORMAT_FLAG,&value)>=0?value:fallback;}
static double GetDouble(mpv_handle* core,const char* name,double fallback){double value=0;return mpv_get_property(core,name,MPV_FORMAT_DOUBLE,&value)>=0&&isfinite(value)?value:fallback;}
static uint32_t Dimension(mpv_handle* core,const char* first,const char* second){int64_t value=0;if(mpv_get_property(core,first,MPV_FORMAT_INT64,&value)<0&&mpv_get_property(core,second,MPV_FORMAT_INT64,&value)<0)return 0;return value>0&&value<=8192?(uint32_t)value:0;}
HRESULT WINAPI ZuneMpv_GetSnapshot(uintptr_t handle,ZuneMpvSnapshot* output){
 Backend* p;HRESULT hr=Lookup(handle,&p);if(FAILED(hr))return hr;if(!output||output->cbSize!=64||output->version!=1)return E_INVALIDARG;
 if(!InterlockedCompareExchange(&p->closing,0,0)){
  EnterCriticalSection(&p->coreLock);
  if(p->core){
   for(int count=0;count<256;count++){
    mpv_event* event=mpv_wait_event(p->core,0);if(!event||event->event_id==MPV_EVENT_NONE)break;
    if((event->reply_userdata&ZMP_TRACK_REPLY)&&(event->event_id==MPV_EVENT_SET_PROPERTY_REPLY||event->event_id==MPV_EVENT_COMMAND_REPLY)){if(p->trackPending)--p->trackPending;if(event->reply_userdata==p->latestTrackReply)p->trackError=MpvResult(event->error);if(event->error<0)Log(p,"track_async_error",MpvResult(event->error),0);}
    else if(event->error<0)Error(p,"mpv_async_error",MpvResult(event->error));
    if(event->event_id==MPV_EVENT_FILE_LOADED){p->loaded=1;p->stopped=0;p->eof=0;Log(p,"file_loaded",S_OK,0);}
    else if(event->event_id==MPV_EVENT_START_FILE){p->loaded=0;AcquireSRWLockExclusive(&p->dataLock);p->snap.state=0;ReleaseSRWLockExclusive(&p->dataLock);}
    else if(event->event_id==MPV_EVENT_END_FILE&&event->data){mpv_event_end_file* end=(mpv_event_end_file*)event->data;if(end->reason==MPV_END_FILE_REASON_ERROR)Error(p,"mpv_end_error",MpvResult(end->error));else if(end->reason==MPV_END_FILE_REASON_EOF)p->eof=1;else if(end->reason==MPV_END_FILE_REASON_STOP){p->stopped=1;p->loaded=0;}}
    else if(event->event_id==MPV_EVENT_SHUTDOWN)Error(p,"unexpected_core_shutdown",E_UNEXPECTED);
   }
   int paused=GetFlag(p->core,"pause",1),seekable=GetFlag(p->core,"seekable",0);double pos=GetDouble(p->core,"time-pos",-1),duration=GetDouble(p->core,"duration",-1),gain=GetDouble(p->core,"volume",40);int muted=GetFlag(p->core,"mute",0);
   uint32_t w=Dimension(p->core,"dwidth","video-out-params/dw"),h=Dimension(p->core,"dheight","video-out-params/dh");double fps=GetDouble(p->core,"container-fps",30);if(fps<1||fps>120)fps=30;
   if(p->loaded)PreserveVideoGeometry(p->core,&p->adjustedAspect,&p->currentAspect,&w,&h);
   /* Seek is asynchronous: an immediate poll can still observe the old EOF.
      Refresh from the authoritative current property so a later false clears it. */
   if(p->loaded)p->eof=GetFlag(p->core,"eof-reached",p->eof);
   if(p->loaded){int audioRc=VideoAudioEffectsRefresh(p->core,&p->audioEffects,0);if(audioRc<0)Log(p,"audio_effects_refresh_failed",MpvResult(audioRc),0);}
   /* A committed disable also removes gain from a paused/open Video. Reading
      the opt-in is only needed while actually above unity. */
   if(gain>100&&!VideoVolumePreference()){
    double safeGain=100;int volumeRc=mpv_set_property(p->core,"volume",MPV_FORMAT_DOUBLE,&safeGain);
    if(volumeRc>=0)gain=safeGain;else Log(p,"volume_disable_failed",MpvResult(volumeRc),0);
   }
   AcquireSRWLockExclusive(&p->dataLock);
   if(p->snap.state!=FAULT){p->snap.state=p->stopped?3:p->eof?4:p->loaded?(paused?2:1):0;p->snap.canSeek=p->loaded&&seekable;int64_t ticks=Ticks(pos);if(ticks>=0)p->snap.position=ticks;ticks=Ticks(duration);if(ticks>=0)p->snap.duration=ticks;}
   p->snap.volume=VideoVolumeFromMpv(gain);p->snap.muted=muted;
   if(w&&h){p->snap.width=w;p->snap.height=h;p->requestedW=w;p->requestedH=h;p->fpsN=(uint32_t)(fps*1000+0.5);p->fpsD=1000;}
   ReleaseSRWLockExclusive(&p->dataLock);if(w&&h)SetEvent(p->wake);
  }
  LeaveCriticalSection(&p->coreLock);
 }
 ULONGLONG closeAt=(ULONGLONG)InterlockedCompareExchange64(&p->closeAt,0,0);
 if(InterlockedCompareExchange(&p->closing,0,0)&&closeAt&&GetTickCount64()-closeAt>15000){
  int timeout=0;AcquireSRWLockExclusive(&p->dataLock);
  if(!InterlockedCompareExchange(&p->cleanupSucceeded,0,0)&&!InterlockedCompareExchange(&p->renderFinished,0,0)){timeout=p->snap.error!=HR_TIMEOUT;p->snap.error=HR_TIMEOUT;p->snap.state=FAULT;}
  ReleaseSRWLockExclusive(&p->dataLock);if(timeout)Log(p,"close_still_running_retained",HR_TIMEOUT,0);
 }
 AcquireSRWLockShared(&p->dataLock);*output=p->snap;ReleaseSRWLockShared(&p->dataLock);
 if(InterlockedCompareExchange(&p->retirementRetry,0,0))output->reserved|=ZMP_RETIREMENT_RETRY_PENDING;
 DWORD workerWait=p->thread?WaitForSingleObject(p->thread,0):WAIT_OBJECT_0;BOOL alive=workerWait==WAIT_TIMEOUT;
 if(alive)output->reserved|=ZMP_RENDER_WORKER_ALIVE;
 /* The closed flag alone is insufficient: require the actual worker exit. */
 if(output->state==CLOSED&&p->thread&&workerWait!=WAIT_OBJECT_0)output->state=0;
 return S_OK;
}
HRESULT WINAPI ZuneMpv_Close(uintptr_t handle){
 Backend* p;HRESULT hr=Lookup(handle,&p);if(FAILED(hr))return hr;
 InterlockedExchange(&p->explicitClose,1);
 if(!RequestClose(p))Log(p,"close_requested",S_OK,0);
 /* Preserve automatically cleaned-up faults until the UI explicitly requests
    retirement; otherwise a fast fault could masquerade as an unseen close. */
 if(InterlockedCompareExchange(&p->cleanupSucceeded,0,0)){AcquireSRWLockExclusive(&p->dataLock);p->snap.state=CLOSED;ReleaseSRWLockExclusive(&p->dataLock);}
 return S_OK;
}
HRESULT WINAPI ZuneMpv_Destroy(uintptr_t handle){
 Backend* p;HRESULT hr=Lookup(handle,&p);if(FAILED(hr))return hr;
 if(!InterlockedCompareExchange(&p->renderFinished,0,0)||(p->thread&&WaitForSingleObject(p->thread,0)!=WAIT_OBJECT_0))return HRESULT_FROM_WIN32(ERROR_BUSY);
 AcquireSRWLockShared(&p->dataLock);uint32_t state=p->snap.state;ReleaseSRWLockShared(&p->dataLock);
 if(state!=CLOSED||p->surface||p->core||p->render||p->device||p->context||InterlockedCompareExchange(&p->callbacks,0,0))return HRESULT_FROM_WIN32(ERROR_BUSY);
 AcquireSRWLockExclusive(&registryLock);Backend** link=&registry;while(*link&&*link!=p)link=&(*link)->next;if(*link!=p){ReleaseSRWLockExclusive(&registryLock);return E_INVALIDARG;}*link=p->next;ReleaseSRWLockExclusive(&registryLock);Log(p,"destroyed",S_OK,p->frameCount);
 if(p->thread)CloseHandle(p->thread);CloseHandle(p->wake);CloseHandle(p->ready);DeleteCriticalSection(&p->coreLock);free(p);return S_OK;
}

HRESULT WINAPI ZuneMpv_GetTracks(uintptr_t handle,ZuneMpvTracksV1* output){
 Backend* p;HRESULT hr=Lookup(handle,&p);if(FAILED(hr))return hr;if(!output)return E_POINTER;if(output->cbSize!=sizeof(*output)||output->version!=1)return E_INVALIDARG;
 ZuneMpvTracksV1 value={0};value.cbSize=sizeof(value);value.version=1;AcquireSRWLockShared(&p->dataLock);value.generation=p->snap.generation;ReleaseSRWLockShared(&p->dataLock);
 if(InterlockedCompareExchange(&p->closing,0,0)||!TryEnterCriticalSection(&p->coreLock)){*output=value;return S_FALSE;}int rc=MPV_ERROR_PROPERTY_UNAVAILABLE;
 if(p->core&&p->loaded&&!InterlockedCompareExchange(&p->closing,0,0)){rc=ZmpReadTracks(p->core,&value);if(rc>=0)value.flags|=ZMP_TRACKS_AVAILABLE;if(p->trackPending)value.flags|=ZMP_TRACKS_PENDING;value.error=p->trackError;}
 LeaveCriticalSection(&p->coreLock);if(rc<0&&!value.error)value.error=MpvResult(rc);*output=value;return rc>=0?S_OK:S_FALSE;
}
static HRESULT SubtitlePath(const wchar_t* path,wchar_t final[32768]){
 if(!path||wcsnlen(path,32768)>=32768)return E_INVALIDARG;wchar_t full[32768];DWORD n=GetFullPathNameW(path,32768,full,NULL);if(!n||n>=32768||n<3||full[1]!=L':'||full[2]!=L'\\'||wcschr(full+2,L':'))return E_INVALIDARG;wchar_t drive[]={full[0],L':',L'\\',0};if(GetDriveTypeW(drive)!=DRIVE_FIXED)return E_ACCESSDENIED;
 HANDLE f=CreateFileW(full,FILE_READ_ATTRIBUTES,FILE_SHARE_READ|FILE_SHARE_WRITE|FILE_SHARE_DELETE,NULL,OPEN_EXISTING,FILE_ATTRIBUTE_NORMAL,NULL);if(f==INVALID_HANDLE_VALUE)return HRESULT_FROM_WIN32(GetLastError());BY_HANDLE_FILE_INFORMATION info;HRESULT hr=S_OK;if(!GetFileInformationByHandle(f,&info))hr=HRESULT_FROM_WIN32(GetLastError());else if(info.dwFileAttributes&(FILE_ATTRIBUTE_DIRECTORY|FILE_ATTRIBUTE_OFFLINE|0x00400000|0x00040000))hr=E_ACCESSDENIED;else{uint64_t bytes=((uint64_t)info.nFileSizeHigh<<32)|info.nFileSizeLow;n=GetFinalPathNameByHandleW(f,final,32768,FILE_NAME_NORMALIZED|VOLUME_NAME_DOS);if(!n||n>=32768)hr=HRESULT_FROM_WIN32(GetLastError());else if(n<=7||wcsncmp(final,L"\\\\?\\",4)||final[5]!=L':'||final[6]!=L'\\'||!bytes||bytes>67108864)hr=E_INVALIDARG;}CloseHandle(f);return hr;
}
HRESULT WINAPI ZuneMpv_LoadSubtitle(uintptr_t handle,const wchar_t* path){
 Backend* p;HRESULT hr=Lookup(handle,&p);if(FAILED(hr))return hr;wchar_t final[32768];hr=SubtitlePath(path,final);if(FAILED(hr)){p->trackError=hr;p->latestTrackReply=(++p->commandId)|ZMP_TRACK_REPLY;Log(p,"subtitle_path_rejected",hr,0);return S_FALSE;}
 char* text=Utf8(final+4);if(!text){p->trackError=E_INVALIDARG;return S_FALSE;}hr=S_FALSE;if(InterlockedCompareExchange(&p->closing,0,0)||!TryEnterCriticalSection(&p->coreLock)){free(text);return S_FALSE;}
 if(p->core&&p->loaded&&!InterlockedCompareExchange(&p->closing,0,0)&&p->trackPending<16){uint64_t request=(++p->commandId)|ZMP_TRACK_REPLY;int rc=ZmpQueueSubtitleFile(p->core,text,request);p->trackError=MpvResult(rc);if(rc>=0){p->latestTrackReply=request;++p->trackPending;hr=S_OK;}else Log(p,"subtitle_load_enqueue_failed",p->trackError,0);}
 LeaveCriticalSection(&p->coreLock);free(text);Log(p,"load_subtitle",hr,0);return hr;
}

HRESULT WINAPI ZuneMpv_GetChapters(uintptr_t handle,ZuneMpvChaptersV1* output){
 Backend* p;HRESULT hr=Lookup(handle,&p);if(FAILED(hr))return hr;if(!output)return E_POINTER;if(output->cbSize!=sizeof(*output)||output->version!=1)return E_INVALIDARG;
 memset(output,0,sizeof(*output));output->cbSize=sizeof(*output);output->version=1;output->currentChapter=-1;
 AcquireSRWLockShared(&p->dataLock);output->generation=p->snap.generation;output->position100ns=p->snap.position;output->duration100ns=p->snap.duration;ReleaseSRWLockShared(&p->dataLock);
 if(InterlockedCompareExchange(&p->closing,0,0)||!TryEnterCriticalSection(&p->coreLock))return S_FALSE;
 int rc=MPV_ERROR_PROPERTY_UNAVAILABLE;
 if(p->core&&p->loaded&&!InterlockedCompareExchange(&p->closing,0,0)){rc=ZmpReadChapters(p->core,output);if(rc>=0)output->flags|=ZMP_CHAPTERS_AVAILABLE;if(p->trackPending)output->flags|=ZMP_CHAPTERS_PENDING;output->error=p->trackError;}
 LeaveCriticalSection(&p->coreLock);if(rc<0&&!output->error)output->error=MpvResult(rc);return rc>=0?S_OK:S_FALSE;
}
HRESULT WINAPI ZuneMpv_SeekChapter(uintptr_t handle,int64_t index){
 Backend* p;HRESULT hr=Lookup(handle,&p);if(FAILED(hr))return hr;if(index<0||index>=65536)return E_INVALIDARG;
 if(InterlockedCompareExchange(&p->closing,0,0)||!TryEnterCriticalSection(&p->coreLock))return S_FALSE;
 hr=S_FALSE;
 if(p->core&&p->loaded&&!InterlockedCompareExchange(&p->closing,0,0)&&p->trackPending<16){uint64_t request=(++p->commandId)|ZMP_TRACK_REPLY;int rc=ZmpQueueChapter(p->core,index,request);p->trackError=MpvResult(rc);if(rc>=0){p->latestTrackReply=request;++p->trackPending;p->eof=0;AcquireSRWLockExclusive(&p->dataLock);++p->snap.generation;ReleaseSRWLockExclusive(&p->dataLock);hr=S_OK;}else Log(p,"chapter_enqueue_failed",p->trackError,index);}
 LeaveCriticalSection(&p->coreLock);Log(p,"seek_chapter",hr,index);return hr;
}

static int ValidLanguagePreference(const char value[128]){
 size_t length=strnlen(value,128);if(length>=128)return 0;
 for(size_t i=0;i<length;i++){unsigned char c=(unsigned char)value[i];if(!((c>='a'&&c<='z')||(c>='A'&&c<='Z')||(c>='0'&&c<='9')||c=='-'||c==','))return 0;}
 return 1;
}
HRESULT WINAPI ZuneMpv_ApplyVideoPreferences(uintptr_t handle,const ZuneMpvVideoPreferencesV1* preferences){
 Backend* p;HRESULT hr=Lookup(handle,&p);if(FAILED(hr))return hr;
 if(!preferences||preferences->cbSize!=sizeof(*preferences)||preferences->version!=1||preferences->subtitleSize>10||preferences->autoLoadMatching>1||!ValidLanguagePreference(preferences->audioLanguages)||!ValidLanguagePreference(preferences->subtitleLanguages))return E_INVALIDARG;
 if(InterlockedCompareExchange(&p->closing,0,0)||!TryEnterCriticalSection(&p->coreLock))return S_FALSE;
 int rc=MPV_ERROR_UNINITIALIZED;
 if(p->core&&!InterlockedCompareExchange(&p->closing,0,0)){
  if(p->subtitleScaleDefault<=0){double original=0;rc=mpv_get_property(p->core,"sub-scale",MPV_FORMAT_DOUBLE,&original);if(rc>=0&&isfinite(original)&&original>0)p->subtitleScaleDefault=original;else rc=MPV_ERROR_PROPERTY_FORMAT;}else rc=0;
  static const double subtitleFactors[]={0.8,1.0,1.25,0.5,0.6,0.7,0.9,1.1,1.5,1.75,2.0};
  double scale=p->subtitleScaleDefault*subtitleFactors[preferences->subtitleSize];
  if(rc>=0)rc=mpv_set_property(p->core,"sub-scale",MPV_FORMAT_DOUBLE,&scale);
  // Language/default and sidecar discovery are opening preferences. Never
  // replace a manually chosen stream or unload a manually added subtitle.
  if(rc>=0&&!p->opened)rc=mpv_set_property_string(p->core,"alang",preferences->audioLanguages);
  if(rc>=0&&!p->opened)rc=mpv_set_property_string(p->core,"slang",preferences->subtitleLanguages);
  if(rc>=0&&!p->opened)rc=mpv_set_property_string(p->core,"sub-auto",preferences->autoLoadMatching?"exact":"no");
 }
 LeaveCriticalSection(&p->coreLock);hr=MpvResult(rc);Log(p,"video_preferences",hr,preferences->subtitleSize);return hr;
}
HRESULT WINAPI ZuneMpv_SetSubtitleDelay(uintptr_t handle,double seconds){
 Backend* p;HRESULT hr=Lookup(handle,&p);if(FAILED(hr))return hr;if(!isfinite(seconds)||seconds< -600.0||seconds>600.0)return E_INVALIDARG;
 if(InterlockedCompareExchange(&p->closing,0,0)||!TryEnterCriticalSection(&p->coreLock))return S_FALSE;
 int rc=MPV_ERROR_UNINITIALIZED;if(p->core&&!InterlockedCompareExchange(&p->closing,0,0))rc=mpv_set_property(p->core,"sub-delay",MPV_FORMAT_DOUBLE,&seconds);
 LeaveCriticalSection(&p->coreLock);hr=MpvResult(rc);Log(p,"subtitle_delay",hr,(int64_t)llround(seconds*1000.0));return hr;
}
HRESULT WINAPI ZuneMpv_VideoAdjustment(uintptr_t handle,uint32_t control,const double* request,double* actual){
 Backend* p;HRESULT hr=Lookup(handle,&p);if(FAILED(hr))return hr;
 if(!actual)return E_POINTER;
 if(control>ZMP_SUBTITLE_DELAY_MS||
    (request&&!VideoAdjustmentValid(control,*request)))return E_INVALIDARG;
 if(InterlockedCompareExchange(&p->closing,0,0)||!TryEnterCriticalSection(&p->coreLock))return S_FALSE;
 hr=S_FALSE;
 if(p->core&&p->loaded&&!InterlockedCompareExchange(&p->closing,0,0)){
  if(control==ZMP_RESET_ADJUSTMENTS){
   ResetVideoAdjustments(p->core,&p->adjustedAspect,&p->currentAspect);
   *actual=0;
   hr=S_OK;
  }else{
   hr=MpvResult(VideoAdjustment(p->core,control,request,actual));
   if(hr==S_OK&&request&&control==ZMP_ASPECT)p->currentAspect=*actual;
  }
 }
 LeaveCriticalSection(&p->coreLock);
 if(hr==S_OK&&(request||control==ZMP_RESET_ADJUSTMENTS)){
  const wchar_t* profile=VideoAdjustmentProfile(p->adjustmentFileId);
  if(control==ZMP_RESET_ADJUSTMENTS)ResetSavedVideoAdjustments(profile);
  else SaveVideoAdjustmentChange(profile,control,*actual);
 }
 return hr;
}
