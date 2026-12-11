#ifndef ZUNE_VIDEO_VOLUME_H
#define ZUNE_VIDEO_VOLUME_H
#include <windows.h>
#include <stdint.h>
#include <math.h>

static int VideoVolumePreference(void){
 HKEY key=NULL;DWORD value=0,type=0,size=sizeof(value);
 LONG rc=RegOpenKeyExW(HKEY_CURRENT_USER,L"Software\\EnhancedZune\\VideoPreferences",0,KEY_QUERY_VALUE,&key);
 if(rc!=ERROR_SUCCESS)return 0;
 rc=RegQueryValueExW(key,L"AllowVolume200",NULL,&type,(BYTE*)&value,&size);RegCloseKey(key);
 return rc==ERROR_SUCCESS&&type==REG_DWORD&&size==sizeof(value)&&value==1;
}
static int VideoVolumeMaximum(void){return VideoVolumePreference()?200:100;}

/* mpv's native soft-volume is cubic. Keep the accepted normal range exact,
   and use a linear signal-gain range only above unity (100..200 => 1x..2x). */
static double VideoVolumeToMpv(int32_t volume){
 return volume<=100?(double)volume:100.0*cbrt((double)volume/100.0);
}
static int32_t VideoVolumeFromMpv(double gain){
 if(!isfinite(gain)||gain<0)return 0;
 double displayed=gain<=100?gain:100.0*pow(gain/100.0,3.0);
 return displayed>200?200:(int32_t)(displayed+0.5);
}
#endif
