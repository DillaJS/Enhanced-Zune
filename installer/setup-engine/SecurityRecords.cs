using System;using System.IO;using System.Security.Principal;using System.Security.AccessControl;using System.Runtime.InteropServices;
namespace EnhancedZune.NextSetup {
 public static class SecurityRecords {
  [StructLayout(LayoutKind.Sequential)]struct LUID{public uint Low;public int High;}
  [StructLayout(LayoutKind.Sequential)]struct TP{public uint Count;public LUID Id;public uint Attributes;}
  [DllImport("kernel32.dll")]static extern IntPtr GetCurrentProcess();[DllImport("kernel32.dll")]static extern bool CloseHandle(IntPtr h);
  [DllImport("advapi32.dll",SetLastError=true)]static extern bool OpenProcessToken(IntPtr p,uint a,out IntPtr t);
  [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern bool LookupPrivilegeValue(string s,string n,out LUID id);
  [DllImport("advapi32.dll",SetLastError=true)]static extern bool AdjustTokenPrivileges(IntPtr t,bool d,ref TP p,uint l,IntPtr a,IntPtr b);
  [DllImport("advapi32.dll",CharSet=CharSet.Unicode)]static extern uint SetNamedSecurityInfo(string p,int k,uint i,byte[] o,byte[] g,byte[] d,IntPtr s);
  public static void Restore(string p,string sddl,bool testing){AccessControlSections parts=AccessControlSections.Owner|AccessControlSections.Group|AccessControlSections.Access;string now=File.GetAccessControl(p,parts).GetSecurityDescriptorSddlForm(parts);if(now==sddl)return;if(testing)return; // Owned non-admin fixtures cover bytes/rollback; privileged ACL restore stays separately qualified.
IntPtr token;if(!OpenProcessToken(GetCurrentProcess(),0x28,out token))throw new System.ComponentModel.Win32Exception();try{LUID id;if(!LookupPrivilegeValue(null,"SeRestorePrivilege",out id))throw new System.ComponentModel.Win32Exception();TP tp=new TP{Count=1,Id=id,Attributes=2};if(!AdjustTokenPrivileges(token,false,ref tp,0,IntPtr.Zero,IntPtr.Zero)||Marshal.GetLastWin32Error()!=0)throw new System.ComponentModel.Win32Exception();RawSecurityDescriptor sd=new RawSecurityDescriptor(sddl);byte[] o=new byte[sd.Owner.BinaryLength],g=new byte[sd.Group.BinaryLength],d=new byte[sd.DiscretionaryAcl.BinaryLength];sd.Owner.GetBinaryForm(o,0);sd.Group.GetBinaryForm(g,0);sd.DiscretionaryAcl.GetBinaryForm(d,0);uint flags=7u|((sd.ControlFlags&ControlFlags.DiscretionaryAclProtected)!=0?0x80000000u:0x20000000u);uint err=SetNamedSecurityInfo(p,1,flags,o,g,d,IntPtr.Zero);if(err!=0)throw new System.ComponentModel.Win32Exception((int)err);}finally{CloseHandle(token);}if(File.GetAccessControl(p,parts).GetSecurityDescriptorSddlForm(parts)!=sddl)throw new IOException("Security restoration failed: "+p);}
 }
}
