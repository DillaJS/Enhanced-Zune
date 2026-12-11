#ifndef ZUNE_VIDEO_ADJUSTMENT_STORE_H
#define ZUNE_VIDEO_ADJUSTMENT_STORE_H

static const wchar_t adjustmentPreferences[]=L"Software\\EnhancedZune\\VideoPreferences";
static const wchar_t adjustmentStore[]=L"Software\\EnhancedZune\\VideoPreferences\\FileAdjustments";
static const wchar_t sharedAdjustmentProfile[]=L"SharedPlaybackAdjustments";
#define ADJUSTMENT_ID_CHARS 96

typedef struct VideoAdjustmentRecord {
 uint32_t version,reserved;
 double values[ZMP_SUBTITLE_DELAY_MS];
} VideoAdjustmentRecord;

static const wchar_t* VideoAdjustmentProfile(const wchar_t* identity){
 DWORD value=0,bytes=sizeof(value);
 if(RegGetValueW(HKEY_CURRENT_USER,adjustmentPreferences,L"RememberPlaybackAdjustments",
    RRF_RT_REG_DWORD,NULL,&value,&bytes)!=ERROR_SUCCESS||bytes!=sizeof(value))return L"";
 if(value==1)return identity;
 if(value==2)return sharedAdjustmentProfile;
 return L"";
}

/* The accepted source is already an explicit local playback path. Read file
   identity via a metadata-only handle without requesting recall or payload. */
static int AdjustmentFileId(const wchar_t* path,wchar_t output[ADJUSTMENT_ID_CHARS]){
 output[0]=0;
 HANDLE file=CreateFileW(path,FILE_READ_ATTRIBUTES,FILE_SHARE_READ|FILE_SHARE_WRITE|FILE_SHARE_DELETE,
                        NULL,OPEN_EXISTING,FILE_FLAG_OPEN_NO_RECALL,NULL);
 if(file==INVALID_HANDLE_VALUE)return 0;
 FILE_ID_INFO identity;BY_HANDLE_FILE_INFORMATION info;
 int haveIdentity=GetFileInformationByHandle(file,&info)&&
    !(info.dwFileAttributes&(FILE_ATTRIBUTE_DIRECTORY|FILE_ATTRIBUTE_OFFLINE|0x00400000|0x00040000))&&
    GetFileInformationByHandleEx(file,FileIdInfo,&identity,sizeof(identity));
 CloseHandle(file);
 if(!haveIdentity)return 0;
 uint64_t lower,upper;
 memcpy(&lower,identity.FileId.Identifier,sizeof(lower));
 memcpy(&upper,identity.FileId.Identifier+sizeof(lower),sizeof(upper));
 if(!(lower||upper))return 0;
 int count=_snwprintf(output,ADJUSTMENT_ID_CHARS,L"v1-%016llx-%016llx%016llx-%08lx%08lx",
    (unsigned long long)identity.VolumeSerialNumber,(unsigned long long)upper,(unsigned long long)lower,
    (unsigned long)info.ftCreationTime.dwHighDateTime,(unsigned long)info.ftCreationTime.dwLowDateTime);
 if(count<=0||count>=ADJUSTMENT_ID_CHARS){output[0]=0;return 0;}
 return 1;
}

static int ValidAdjustmentRecord(const VideoAdjustmentRecord* record){
 if(record->version!=1||record->reserved)return 0;
 for(uint32_t control=ZMP_BRIGHTNESS;control<=ZMP_SUBTITLE_DELAY_MS;control++)
  if(!VideoAdjustmentValid(control,record->values[control-1]))return 0;
 return 1;
}

static int ReadVideoAdjustments(const wchar_t* identity,VideoAdjustmentRecord* output){
 VideoAdjustmentRecord record={0};DWORD bytes=sizeof(record);
 if(!identity[0]||RegGetValueW(HKEY_CURRENT_USER,adjustmentStore,identity,
    RRF_RT_REG_BINARY,NULL,&record,&bytes)!=ERROR_SUCCESS||bytes!=sizeof(record)||!ValidAdjustmentRecord(&record))return 0;
 *output=record;
 return 1;
}

static void SaveVideoAdjustments(const wchar_t* identity,const VideoAdjustmentRecord* record){
 if(!identity[0])return;
 HKEY key=NULL;
 if(RegCreateKeyExW(HKEY_CURRENT_USER,adjustmentStore,0,NULL,0,KEY_SET_VALUE,NULL,&key,NULL)!=ERROR_SUCCESS)return;
 RegSetValueExW(key,identity,0,REG_BINARY,(const BYTE*)record,sizeof(*record));
 RegCloseKey(key);
}

/* An already-playing file can still be displaying its old profile after a
   scope change. Persist only the edited property to the newly selected scope. */
static void SaveVideoAdjustmentChange(const wchar_t* profile,uint32_t control,double value){
 if(!profile[0]||!VideoAdjustmentValid(control,value))return;
 VideoAdjustmentRecord record={1,0,{0}};
 ReadVideoAdjustments(profile,&record);
 record.values[control-1]=value;
 SaveVideoAdjustments(profile,&record);
}

static void ResetSavedVideoAdjustments(const wchar_t* profile){
 const VideoAdjustmentRecord defaults={1,0,{0}};
 SaveVideoAdjustments(profile,&defaults);
}
#endif
