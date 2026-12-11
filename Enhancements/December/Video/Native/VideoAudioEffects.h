#ifndef ZUNE_VIDEO_AUDIO_EFFECTS_H
#define ZUNE_VIDEO_AUDIO_EFFECTS_H
#include <windows.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <mpv/client.h>

/* Only these two optional processing choices belong to this labelled filter.
   Caller owns the mpv thread/core lock. Never call under the snapshot data lock. */
typedef struct VideoAudioEffectsState {
 uint64_t due;
 int initialized,lastFlags;
 char lastLayout[128],lastGraph[2048];
} VideoAudioEffectsState;

#ifndef ZUNE_AUDIO_EFFECTS_NOW
#define ZUNE_AUDIO_EFFECTS_NOW() GetTickCount64()
#endif
#ifndef ZUNE_AUDIO_EFFECTS_FLAGS
static int VideoAudioEffectsReadFlags(void){
 HKEY key=NULL;int flags=0;
 if(RegOpenKeyExW(HKEY_CURRENT_USER,L"Software\\EnhancedZune\\VideoPreferences",0,KEY_QUERY_VALUE,&key)!=ERROR_SUCCESS)return 0;
 const wchar_t* names[]={L"EnhanceDialogue",L"ReduceLoudEffects"};
 for(int i=0;i<2;i++){DWORD type=0,size=sizeof(DWORD),value=0;if(RegQueryValueExW(key,names[i],NULL,&type,(BYTE*)&value,&size)==ERROR_SUCCESS&&type==REG_DWORD&&size==sizeof(DWORD)&&value==1)flags|=1<<i;}
 RegCloseKey(key);return flags;
}
#define ZUNE_AUDIO_EFFECTS_FLAGS() VideoAudioEffectsReadFlags()
#endif

static const char* VideoAudioEffectsDialogue(const char* layout){
 /* For stereo fronts, raise mid by3dB while leaving side unchanged. No FFT,
    sample buffering, timing shift, downmix or channel-layout substitution. */
 if(!strcmp(layout,"stereo"))return "pan=stereo|FL=1.2062687725*FL+0.2062687725*FR|FR=0.2062687725*FL+1.2062687725*FR";
 if(!strcmp(layout,"2.1"))return "pan=2.1|FL=1.2062687725*FL+0.2062687725*FR|FR=0.2062687725*FL+1.2062687725*FR|LFE=LFE";
 if(!strcmp(layout,"quad"))return "pan=quad|FL=1.2062687725*FL+0.2062687725*FR|FR=0.2062687725*FL+1.2062687725*FR|BL=BL|BR=BR";
 if(!strcmp(layout,"quad(side)"))return "pan=quad(side)|FL=1.2062687725*FL+0.2062687725*FR|FR=0.2062687725*FL+1.2062687725*FR|SL=SL|SR=SR";
 /* An existing front center already carries most dialogue in typical mixes.
    Preserve every other channel, including the subwoofer, exactly. */
 if(!strcmp(layout,"3.0"))return "pan=3.0|FL=FL|FR=FR|FC=1.412537545*FC";
 if(!strcmp(layout,"4.0"))return "pan=4.0|FL=FL|FR=FR|FC=1.412537545*FC|BC=BC";
 if(!strcmp(layout,"5.0"))return "pan=5.0|FL=FL|FR=FR|FC=1.412537545*FC|BL=BL|BR=BR";
 if(!strcmp(layout,"5.0(side)"))return "pan=5.0(side)|FL=FL|FR=FR|FC=1.412537545*FC|SL=SL|SR=SR";
 if(!strcmp(layout,"5.1"))return "pan=5.1|FL=FL|FR=FR|FC=1.412537545*FC|LFE=LFE|BL=BL|BR=BR";
 if(!strcmp(layout,"5.1(side)"))return "pan=5.1(side)|FL=FL|FR=FR|FC=1.412537545*FC|LFE=LFE|SL=SL|SR=SR";
 if(!strcmp(layout,"7.1"))return "pan=7.1|FL=FL|FR=FR|FC=1.412537545*FC|LFE=LFE|BL=BL|BR=BR|SL=SL|SR=SR";
 /* Mono has no separate dialogue bed to emphasize. Unknown layouts bypass
    this effect instead of silently converting or dropping their channels. */
 return NULL;
}

static int VideoAudioEffectsRefresh(mpv_handle* core,VideoAudioEffectsState* state,int force){
 if(!core||!state)return MPV_ERROR_INVALID_PARAMETER;
 uint64_t now=(uint64_t)ZUNE_AUDIO_EFFECTS_NOW();if(!force&&state->initialized&&now<state->due)return 0;
 state->due=now+250;state->initialized=1;
 int flags=ZUNE_AUDIO_EFFECTS_FLAGS()&3;
 char layout[128]="",graph[2048]="",spec[2080];
 char* actual=mpv_get_property_string(core,"audio-params/channels");
 if(actual){snprintf(layout,sizeof(layout),"%s",actual);mpv_free(actual);}
 const char* dialogue=(flags&1)?VideoAudioEffectsDialogue(layout):NULL;
 const char* compression=(flags&2)?"acompressor=mode=downward:threshold=0.1258925412:ratio=4:attack=10:release=200:makeup=1:knee=2.82843:link=maximum:detection=peak:mix=1":NULL;
 if(dialogue||compression){int length=snprintf(graph,sizeof(graph),"%s%s%s",dialogue?dialogue:"",dialogue&&compression?",":"",compression?compression:"");if(length<0||(size_t)length>=sizeof(graph))return MPV_ERROR_INVALID_PARAMETER;}
 if(strcmp(graph,state->lastGraph)){
  /* The pinned mpv atomically replaces an existing same-labelled entry on add.
     Keep unrelated labels and avoid remove+add's second reconfiguration. */
  if(graph[0]){int length=snprintf(spec,sizeof(spec),"@zune_sound:lavfi=[%s]",graph);if(length<0||(size_t)length>=sizeof(spec))return MPV_ERROR_INVALID_PARAMETER;const char* add[]={"af","add",spec,NULL};int rc=mpv_command(core,add);if(rc<0)return rc;snprintf(state->lastGraph,sizeof(state->lastGraph),"%s",graph);}
  else if(state->lastGraph[0]){const char* remove[]={"af","remove","@zune_sound",NULL};int rc=mpv_command(core,remove);if(rc<0)return rc;state->lastGraph[0]=0;}
 }
 state->lastFlags=flags;snprintf(state->lastLayout,sizeof(state->lastLayout),"%s",layout);return 0;
}
#endif
