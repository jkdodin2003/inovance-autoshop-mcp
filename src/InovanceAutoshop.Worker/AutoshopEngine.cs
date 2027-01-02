using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using static InovanceAutoshop.Worker.NativeInterop;

namespace InovanceAutoshop.Worker;

public sealed unsafe partial class AutoshopEngine
{
    public string AutoShopDir { get; }
    public string AutoShopVersion { get; private set; } = "4.12.0.3";

    private IntPtr _hIm;
    private IntPtr _elemMgr;
    private IntPtr _pubMgr;
    private IntPtr _qCreater;
    private IntPtr _h123Factory;
    private IntPtr _h530Factory;
    private IntPtr _hwndMsg;
    private IntPtr _fakeCWnd;
    private int* _pBaseDataIsH530;

    // InterfaceMgr function pointers
    private delegate* unmanaged[Cdecl]<IntPtr> _fnGetStCompiler;
    private delegate* unmanaged[Cdecl]<int, void> _fnSetCheckVar;
    private delegate* unmanaged[Cdecl]<IntPtr, void> _fnSetLdProdVer;
    private delegate* unmanaged[Cdecl]<IntPtr, void> _fnSetFileSysVer;
    private delegate* unmanaged[Cdecl]<int> _fnClearAllErr;
    private delegate* unmanaged[Cdecl]<IntPtr, void> _fnUpdateErrFileList;
    private delegate* unmanaged[Cdecl]<int> _fnCheckHaveErr;
    private delegate* unmanaged[Cdecl]<int, int, IntPtr, int> _fnGetErrMsgW;
    private delegate* unmanaged[Thiscall]<IntPtr, IntPtr> _fnTagErrCtor;
    private delegate* unmanaged[Thiscall]<IntPtr, void> _fnTagErrDtor;
    private delegate* unmanaged[Cdecl]<uint> _fnGetProjMd5Ver;
    private delegate* unmanaged[Cdecl]<uint, void> _fnSetProjMd5Ver;
    private delegate* unmanaged[Cdecl]<int, void> _fnSetProjEncodingFormat;
    private delegate* unmanaged[Cdecl]<IntPtr> _fnGetSysResFactory;
    private delegate* unmanaged[Cdecl]<IntPtr, void> _fnSetGcmModal;
    private delegate* unmanaged[Cdecl]<GcmAddrRange16, void> _fnSetGcmAddrRange;
    private delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, uint, IntPtr, int, int, int> _fnInitSysRes;
    private delegate* unmanaged[Cdecl]<IntPtr, IntPtr*, int, int, int, IntPtr> _fnImportLib;
    private delegate* unmanaged[Cdecl]<IntPtr, int, int> _fnSyncLibToSys;
    private delegate* unmanaged[Cdecl]<void> _fnReleaseSysRes;
    private delegate* unmanaged[Cdecl]<IntPtr, IntPtr> _fnLoadStru;
    private delegate* unmanaged[Cdecl]<IntPtr, IntPtr> _fnLoadFB;
    private delegate* unmanaged[Cdecl]<IntPtr, IntPtr> _fnLoadVarTbl;
    private delegate* unmanaged[Cdecl]<IntPtr, int, IntPtr, IntPtr> _fnCreateEtherCATVar;
    private delegate* unmanaged[Cdecl]<void> _fnClearEtherCATVarTable;
    private delegate* unmanaged[Cdecl]<IntPtr, IntPtr> _fnGetVarByName;
    private delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr> _fnAddVar2Table;
    private delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr> _fnCreateFbInst;
    private delegate* unmanaged[Cdecl]<IntPtr> _fnGetFbInstTbl;
    private delegate* unmanaged[Cdecl]<IntPtr, int> _fnGetDataTypeByName;
    private delegate* unmanaged[Cdecl]<void> _fnClearVarTblOrder;
    private delegate* unmanaged[Cdecl]<IntPtr, void> _fnAddVarTblName;
    private delegate* unmanaged[Cdecl]<IntPtr, int> _fnUpdateVar2Alias;
    private delegate* unmanaged[Cdecl]<int> _fnUpdateVarAliasElem;
    private delegate* unmanaged[Cdecl]<int, long*, int*, uint> _fnAllocUdVarAddr3;
    private delegate* unmanaged[Cdecl]<void> _fnSaveVarIdInfo;

    private readonly Dictionary<string, bool> _dllLoadStatus = new(StringComparer.OrdinalIgnoreCase);

    public AutoshopEngine(string autoShopDir)
    {
        AutoShopDir = Path.GetFullPath(autoShopDir);
    }

    public object Initialize()
    {
        string exePath = Path.Combine(AutoShopDir, "AutoShop.exe");
        if (File.Exists(exePath))
        {
            AutoShopVersion = DetectTrueAutoShopVersion(exePath, AutoShopDir);
        }

        Environment.CurrentDirectory = AutoShopDir;
        SetDllDirectoryW(AutoShopDir);

        string[] coreDlls =
        [
            "InterfaceMgr.dll",
            "global.dll",
            "Parser.dll",
            "CrossInfoEntity.dll",
            "ElementEntity.dll",
            "H530SysResMgr.dll",
            "H530Communicate.dll",
            "STCompiler.dll",
            "Converter.dll",
            "H530Converter.dll"
        ];

        foreach (string dll in coreDlls)
        {
            string full = Path.Combine(AutoShopDir, dll);
            IntPtr h = File.Exists(full) ? LoadLibraryW(full) : IntPtr.Zero;
            _dllLoadStatus[dll] = h != IntPtr.Zero;
            if (dll.Equals("InterfaceMgr.dll", StringComparison.OrdinalIgnoreCase))
                _hIm = h;
        }

        if (_hIm == IntPtr.Zero)
            throw new InvalidOperationException("Failed to load InterfaceMgr.dll from AutoShop directory.");

        int hookedCount = InstallGetModuleFileNameHooks(AutoShopDir);

        IntPtr hMfc = GetModuleHandleW("mfc90u.dll");
        if (hMfc == IntPtr.Zero)
        {
            foreach (ProcessModule pm in Process.GetCurrentProcess().Modules)
            {
                if (pm.ModuleName.Equals("mfc90u.dll", StringComparison.OrdinalIgnoreCase))
                {
                    hMfc = pm.BaseAddress;
                    break;
                }
            }
        }
        if (hMfc == IntPtr.Zero)
            throw new InvalidOperationException("mfc90u.dll not loaded. Ensure VC++ 2008 x86 runtime / AutoShop dependencies are present.");

        CStringCtorW = (delegate* unmanaged[Thiscall]<IntPtr, char*, IntPtr>)GetProcAddressOrdinal(hMfc, (IntPtr)286);
        CStringDtorW = (delegate* unmanaged[Thiscall]<IntPtr, void>)GetProcAddressOrdinal(hMfc, (IntPtr)600);
        CStringAssignW = (delegate* unmanaged[Thiscall]<IntPtr, char*, IntPtr>)GetProcAddressOrdinal(hMfc, (IntPtr)813);

        // Headless CWinApp + AfxWinInit + zero-popup DoMessageBox / DoWaitCursor overrides
        var fnWinAppCtor = (delegate* unmanaged[Thiscall]<IntPtr, char*, IntPtr>)GetProcAddressOrdinal(hMfc, (IntPtr)589);
        var fnAfxWinInit = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, char*, int, int>)GetProcAddressOrdinal(hMfc, (IntPtr)1271);
        IntPtr pWinApp = Marshal.AllocHGlobal(512);
        new Span<byte>((void*)pWinApp, 512).Clear();
        fixed (char* pAppName = "InovanceAutoshopHeadlessWorker", pCmd = "")
        {
            fnWinAppCtor(pWinApp, pAppName);
            fnAfxWinInit(GetModuleHandleW(null), IntPtr.Zero, pCmd, 0);
            IntPtr origVtbl = *(IntPtr*)pWinApp;
            IntPtr customVtbl = Marshal.AllocHGlobal(64 * IntPtr.Size);
            Buffer.MemoryCopy((void*)origVtbl, (void*)customVtbl, 64 * IntPtr.Size, 64 * IntPtr.Size);
            *((IntPtr*)customVtbl + 40) = (IntPtr)(delegate* unmanaged[Thiscall]<IntPtr, IntPtr, uint, uint, int>)&HeadlessDoMessageBox;
            *((IntPtr*)customVtbl + 41) = (IntPtr)(delegate* unmanaged[Thiscall]<IntPtr, int, void>)&HeadlessDoWaitCursor;
            *(IntPtr*)pWinApp = customVtbl;
        }

        var fnInitResource = (delegate* unmanaged[Cdecl]<IntPtr>)GetProcAddress(_hIm, "?g_InitResource@@YAPAUHINSTANCE__@@XZ");
        if (fnInitResource != null) fnInitResource();

        var fnGetElemMgr = (delegate* unmanaged[Cdecl]<IntPtr>)GetProcAddress(_hIm, "?GetElementEntityMgr@CInterfaceMgr@@SAPAVCElementEntityMgr@@XZ");
        var fnGetPublicMgr = (delegate* unmanaged[Cdecl]<IntPtr>)GetProcAddress(_hIm, "?GetPublicMgr@CInterfaceMgr@@SAPAVCPublicMgr@@XZ");
        var fnQueryerInst = (delegate* unmanaged[Cdecl]<IntPtr>)GetProcAddress(_hIm, "?Instance@IQueryerCreater@@SAPAV1@XZ");
        var fnH123UFactory = (delegate* unmanaged[Cdecl]<IntPtr>)GetProcAddress(_hIm, "?getInstance@CH123UCompilerFactory@@SAPAV1@XZ");
        var fnH530Factory = (delegate* unmanaged[Cdecl]<IntPtr>)GetProcAddress(_hIm, "?getInstance@CH530CompileFactory@@SAPAV1@XZ");
        _fnGetStCompiler = (delegate* unmanaged[Cdecl]<IntPtr>)GetProcAddress(_hIm, "?getInstance@CSTCompiler@@SAPAV1@XZ");
        _fnSetCheckVar = (delegate* unmanaged[Cdecl]<int, void>)GetProcAddress(_hIm, "?SetCheckVar@ICompileExecuter@@SAXH@Z");
        _fnSetLdProdVer = (delegate* unmanaged[Cdecl]<IntPtr, void>)GetProcAddress(_hIm, "?SetProductVer@CLDData@@SAXV?$CStringT@_WV?$StrTraitMFC_DLL@_WV?$ChTraitsCRT@_W@ATL@@@@@ATL@@@Z");
        _fnSetFileSysVer = (delegate* unmanaged[Cdecl]<IntPtr, void>)GetProcAddress(_hIm, "?SetFileSysVer@CBaseData@@SAXV?$CStringT@_WV?$StrTraitMFC_DLL@_WV?$ChTraitsCRT@_W@ATL@@@@@ATL@@@Z");
        var fnResCenterInst = (delegate* unmanaged[Cdecl]<void>)GetProcAddress(_hIm, "?Instance@CResourceCenter@@CAXXZ");
        IntPtr* pGdiItemsAutoPtr = (IntPtr*)GetProcAddress(_hIm, "?m_pGDIItems@CResourceCenter@@0V?$auto_ptr@VCGDIItems@@@std@@A");
        _pBaseDataIsH530 = (int*)GetProcAddress(_hIm, "?m_bIsH530@CBaseData@@2HA");

        IntPtr* pGetEncrypted = (IntPtr*)GetProcAddress(_hIm, "?m_pGetEncrypted@CBaseData@@2P6AHV?$CStringT@_WV?$StrTraitMFC_DLL@_WV?$ChTraitsCRT@_W@ATL@@@@@ATL@@@ZA");
        if (pGetEncrypted != null)
            *pGetEncrypted = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, int>)&HeadlessGetEncrypted;

        _fnClearAllErr = (delegate* unmanaged[Cdecl]<int>)GetProcAddress(_hIm, "?ClearAllMessage@CErrorCenter@@SAHXZ");
        _fnUpdateErrFileList = (delegate* unmanaged[Cdecl]<IntPtr, void>)GetProcAddress(_hIm, "?UpdateFileList@CErrorCenter@@SAXPAV?$CList@UtagFileProp@@AAU1@@@@Z");
        _fnCheckHaveErr = (delegate* unmanaged[Cdecl]<int>)GetProcAddress(_hIm, "?CheckHaveError@CErrorCenter@@SAHXZ");
        _fnGetErrMsgW = (delegate* unmanaged[Cdecl]<int, int, IntPtr, int>)GetProcAddress(_hIm, "?GetMessageW@CErrorCenter@@SAHJW4EnumErrorDisplayPage@@PAUtagErrorMessage@@@Z");
        _fnTagErrCtor = (delegate* unmanaged[Thiscall]<IntPtr, IntPtr>)GetProcAddress(_hIm, "??0tagErrorMessage@@QAE@XZ");
        _fnTagErrDtor = (delegate* unmanaged[Thiscall]<IntPtr, void>)GetProcAddress(_hIm, "??1tagErrorMessage@@QAE@XZ");
        _fnGetProjMd5Ver = (delegate* unmanaged[Cdecl]<uint>)GetProcAddress(_hIm, "?GetProjMD5Version@IH530SysResMgr@@SAKXZ");
        _fnSetProjMd5Ver = (delegate* unmanaged[Cdecl]<uint, void>)GetProcAddress(_hIm, "?SetProjMD5Version@IH530SysResMgr@@SAXK@Z");
        _fnSetProjEncodingFormat = (delegate* unmanaged[Cdecl]<int, void>)GetProcAddress(_hIm, "?SetProjEncodingFormat@IH530SysResMgr@@SAXW4EnumEncodingFormat@@@Z");
        if (_fnSetProjMd5Ver != null) _fnSetProjMd5Ver(8);

        _fnGetSysResFactory = (delegate* unmanaged[Cdecl]<IntPtr>)GetProcAddress(_hIm, "?GetSysResMgrFactory@CInterfaceMgr@@SAPAVCH530SysResMgrFactory@@XZ");
        _fnSetGcmModal = (delegate* unmanaged[Cdecl]<IntPtr, void>)GetProcAddress(_hIm, "?SetGCMModal@IH530SysResMgr@@SAXV?$CStringT@_WV?$StrTraitMFC_DLL@_WV?$ChTraitsCRT@_W@ATL@@@@@ATL@@@Z");
        _fnSetGcmAddrRange = (delegate* unmanaged[Cdecl]<GcmAddrRange16, void>)GetProcAddress(_hIm, "?SetGcmAddrRange@IH530SysResMgr@@SAXUtagGcmAddrRange@@@Z");
        _fnInitSysRes = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, uint, IntPtr, int, int, int>)
            GetProcAddress(_hIm, "?InitSysRes@IH530SysResMgr@@SAHPAV?$CList@UtagFileProp@@AAU1@@@V?$CStringT@_WV?$StrTraitMFC_DLL@_WV?$ChTraitsCRT@_W@ATL@@@@@ATL@@111I1HH@Z");
        _fnImportLib = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr*, int, int, int, IntPtr>)
            GetProcAddress(_hIm, "?ImportLib@IH530SysResMgr@@SAPAVCH530LibData@@V?$CStringT@_WV?$StrTraitMFC_DLL@_WV?$ChTraitsCRT@_W@ATL@@@@@ATL@@AAV34@HHH@Z");
        _fnSyncLibToSys = (delegate* unmanaged[Cdecl]<IntPtr, int, int>)
            GetProcAddress(_hIm, "?SyncLibToSys@IH530SysResMgr@@SAHPAVCH530LibData@@H@Z");
        _fnReleaseSysRes = (delegate* unmanaged[Cdecl]<void>)GetProcAddress(_hIm, "?ReleaseSysRes@IH530SysResMgr@@SAXXZ");

        var fnSetAxisMgrCb = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>)
            GetProcAddress(_hIm, "?SetAxisMgrCallBack@IH530SysResMgr@@SAXP6AHHV?$CStringT@_WV?$StrTraitMFC_DLL@_WV?$ChTraitsCRT@_W@ATL@@@@@ATL@@AAV?$list@V?$CStringT@_WV?$StrTraitMFC_DLL@_WV?$ChTraitsCRT@_W@ATL@@@@@ATL@@V?$allocator@V?$CStringT@_WV?$StrTraitMFC_DLL@_WV?$ChTraitsCRT@_W@ATL@@@@@ATL@@@std@@@std@@PAX@Z2@Z");
        var fnSetMbTcpCb = (delegate* unmanaged[Cdecl]<IntPtr, void>)
            GetProcAddress(_hIm, "?SetMbTCPCallBack@IH530SysResMgr@@SAXP6A?AV?$CStringT@_WV?$StrTraitMFC_DLL@_WV?$ChTraitsCRT@_W@ATL@@@@@ATL@@V23@@Z@Z");
        if (fnSetAxisMgrCb != null)
            fnSetAxisMgrCb((IntPtr)(delegate* unmanaged[Cdecl]<int, IntPtr, IntPtr, IntPtr, int>)&HeadlessAxisMgrCallBack, IntPtr.Zero);
        if (fnSetMbTcpCb != null)
            fnSetMbTcpCb((IntPtr)(delegate* unmanaged[Cdecl]<IntPtr*, IntPtr, IntPtr*>)&HeadlessMbTCPCallBack);

        FnTextBaseGetText = (delegate* unmanaged[Thiscall]<IntPtr, IntPtr>)GetProcAddress(_hIm, "?GetText@CTextBaseData@@QAEABV?$CStringT@_WV?$StrTraitMFC_DLL@_WV?$ChTraitsCRT@_W@ATL@@@@@ATL@@XZ");
        FnGetUdDataByName = (delegate* unmanaged[Cdecl]<IntPtr, int, IntPtr>)GetProcAddress(_hIm, "?GetUDDataByName@IH530SysResMgr@@SAPAVCH530UDTypeData@@V?$CStringT@_WV?$StrTraitMFC_DLL@_WV?$ChTraitsCRT@_W@ATL@@@@@ATL@@H@Z");
        FnGetLibUdNameInfo = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr*, IntPtr*, int>)GetProcAddress(_hIm, "?GetLibUDTypeNameInfo@IH530SysResMgr@@SAHV?$CStringT@_WV?$StrTraitMFC_DLL@_WV?$ChTraitsCRT@_W@ATL@@@@@ATL@@AAV23@1@Z");

        _fnLoadStru = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr>)GetProcAddress(_hIm, "?LoadStru@IH530SysResMgr@@SAPAVCH530StructTypeData@@V?$CStringT@_WV?$StrTraitMFC_DLL@_WV?$ChTraitsCRT@_W@ATL@@@@@ATL@@@Z");
        _fnLoadFB = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr>)GetProcAddress(_hIm, "?LoadFB@IH530SysResMgr@@SAPAVCH530UDTypeData@@V?$CStringT@_WV?$StrTraitMFC_DLL@_WV?$ChTraitsCRT@_W@ATL@@@@@ATL@@@Z");
        _fnLoadVarTbl = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr>)GetProcAddress(_hIm, "?LoadVarTbl@IH530SysResMgr@@SAPAVCH530VarTable@@V?$CStringT@_WV?$StrTraitMFC_DLL@_WV?$ChTraitsCRT@_W@ATL@@@@@ATL@@@Z");
        _fnCreateEtherCATVar = (delegate* unmanaged[Cdecl]<IntPtr, int, IntPtr, IntPtr>)GetProcAddress(_hIm, "?CreateEtherCATVar@IH530SysResMgr@@SAPAVCH530Var@@V?$CStringT@_WV?$StrTraitMFC_DLL@_WV?$ChTraitsCRT@_W@ATL@@@@@ATL@@W4EnumGCMDataType@@0@Z");
        _fnClearEtherCATVarTable = (delegate* unmanaged[Cdecl]<void>)GetProcAddress(_hIm, "?ClearEtherCATVarTable@IH530SysResMgr@@SAXXZ");
        _fnGetVarByName = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr>)GetProcAddress(_hIm, "?GetVarByName@IH530SysResMgr@@SAPAVCH530Var@@V?$CStringT@_WV?$StrTraitMFC_DLL@_WV?$ChTraitsCRT@_W@ATL@@@@@ATL@@@Z");
        _fnAddVar2Table = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr>)GetProcAddress(_hIm, "?AddVar2Table@IH530SysResMgr@@SAPAVCH530Var@@V?$CStringT@_WV?$StrTraitMFC_DLL@_WV?$ChTraitsCRT@_W@ATL@@@@@ATL@@0PAVCH530VarTable@@@Z");
        _fnCreateFbInst = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr>)GetProcAddress(_hIm, "?CreateFBInstance@IH530SysResMgr@@SAPAVCH530Var@@V?$CStringT@_WV?$StrTraitMFC_DLL@_WV?$ChTraitsCRT@_W@ATL@@@@@ATL@@0@Z");
        _fnGetFbInstTbl = (delegate* unmanaged[Cdecl]<IntPtr>)GetProcAddress(_hIm, "?GetFBInstTbl@IH530SysResMgr@@SAPAVCH530VarTable@@XZ");
        _fnGetDataTypeByName = (delegate* unmanaged[Cdecl]<IntPtr, int>)GetProcAddress(_hIm, "?GetDataTypeByName@IH530SysResMgr@@SA?AW4EnumGCMDataType@@V?$CStringT@_WV?$StrTraitMFC_DLL@_WV?$ChTraitsCRT@_W@ATL@@@@@ATL@@@Z");
        _fnClearVarTblOrder = (delegate* unmanaged[Cdecl]<void>)GetProcAddress(_hIm, "?ClearVarTblOrder@IH530SysResMgr@@SAXXZ");
        _fnAddVarTblName = (delegate* unmanaged[Cdecl]<IntPtr, void>)GetProcAddress(_hIm, "?AddVarTblName@IH530SysResMgr@@SAXV?$CStringT@_WV?$StrTraitMFC_DLL@_WV?$ChTraitsCRT@_W@ATL@@@@@ATL@@@Z");
        _fnUpdateVar2Alias = (delegate* unmanaged[Cdecl]<IntPtr, int>)GetProcAddress(_hIm, "?UpdateVar2Alias@IH530SysResMgr@@SAHPAVCH530Var@@@Z");
        _fnUpdateVarAliasElem = (delegate* unmanaged[Cdecl]<int>)GetProcAddress(_hIm, "?UpdateVarAliasElem@IH530SysResMgr@@SAHXZ");
        _fnAllocUdVarAddr3 = (delegate* unmanaged[Cdecl]<int, long*, int*, uint>)GetProcAddress(_hIm, "?AllocUDVarAddr@IH530SysResMgr@@SAIHABUtagSysResPrjInfo@@AAH@Z");
        _fnSaveVarIdInfo = (delegate* unmanaged[Cdecl]<void>)GetProcAddress(_hIm, "?SaveVarIDInfo@IH530SysResMgr@@SAXXZ");

        InitializeV1NativeExports();

        _elemMgr = fnGetElemMgr();
        ElemMgrStatic = _elemMgr;
        _pubMgr = fnGetPublicMgr();
        _qCreater = fnQueryerInst();
        _h123Factory = fnH123UFactory();
        _h530Factory = fnH530Factory();

        SetArchitectureFlag(isH530: true);
        SetProjectEncodingAndAuth("GB2312", "");

        // Initialize GDI layout metric table for headless Ladder element sizing
        fnResCenterInst();
        IntPtr pGdiItems = pGdiItemsAutoPtr != null ? *pGdiItemsAutoPtr : IntPtr.Zero;
        {
            IntPtr pBootLd = CreateLDData();
            var fnCreateElem = (delegate* unmanaged[Thiscall]<IntPtr, int, int, IntPtr>)GetVSlot(pBootLd, 10);
            IntPtr pBootElem = fnCreateElem(pBootLd, 0, 0);
            var fnSetElemGdi = (delegate* unmanaged[Thiscall]<IntPtr, IntPtr, void>)GetVSlot(pBootElem, 110);
            fnSetElemGdi(pBootElem, pGdiItems);
        }

        // Message-only window (HWND_MESSAGE = -3) for async compiler completion notifications
        _hwndMsg = CreateWindowExW(0, "STATIC", "AutoshopHeadlessWorkerMsg", 0, 0, 0, 0, 0, (IntPtr)(-3), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        _fakeCWnd = Marshal.AllocHGlobal(256);
        new Span<byte>((void*)_fakeCWnd, 256).Clear();
        *(IntPtr*)(_fakeCWnd + 0x20) = _hwndMsg;

        return new
        {
            ok = true,
            autoShopDir = AutoShopDir,
            autoShopVersion = AutoShopVersion,
            iatHooksPatched = hookedCount
        };
    }

    public object ExecuteJson(string reqJson)
    {
        using var doc = JsonDocument.Parse(reqJson);
        JsonElement root = doc.RootElement;
        string action = root.TryGetProperty("action", out var ap) ? ap.GetString() ?? "" : "";
        JsonElement args = root.TryGetProperty("args", out var argProp) && argProp.ValueKind == JsonValueKind.Object
            ? argProp
            : default;

        InterceptedMessageBoxes.Clear();
        try
        {
            return action switch
            {
                "doctor" => HandleDoctor(),
                "list_models" => HandleListModels(args),
                "unpack_hcpp" => HandleUnpackHcpp(args),
                "pack_hcpp" => HandlePackHcpp(args),
                "create_project" => HandleCreateProject(args),
                "inspect_project" => HandleInspectProject(args),
                "upsert_enums" => HandleTransactionalAction("upsert_enums", args),
                "upsert_structs" => HandleTransactionalAction("upsert_structs", args),
                "upsert_variables" => HandleTransactionalAction("upsert_variables", args),
                "read_variable_data_values" => HandleReadVariableDataValues(args),
                "upsert_variable_data_values" => HandleTransactionalAction("upsert_variable_data_values", args),
                "delete_variables" => HandleTransactionalAction("delete_variables", args),
                "write_ladder_il" => HandleTransactionalAction("write_ladder_il", args),
                "convert_ladder_inplace" => HandleTransactionalAction("convert_ladder_inplace", args),
                IsolatedConversionRunner.RawActionName => HandleConvertLadderInplaceChild(args),
                IsolatedTxNativeRunner.RawActionName => HandleTxNativeTasksChild(args),
                IsolatedTxNativeRunner.RawOpsActionName => HandleTxOpsChild(args),
                "capture_ladder" => HandleCaptureLadder(args),
                "gui_probe" => HandleGuiProbe(args),
                "read_pou" => HandleReadPou(args),
                "read_ladder_structure" => HandleReadLadderStructure(args),
                IsolatedLdStructureRunner.RawActionName => HandleReadLadderStructureChild(args),
                "read_modbus_mappings" => HandleReadModbusMappings(args),
                "review_modbus_mappings" => HandleReviewModbusMappings(args),
                "diagnose_ethercat" => HandleDiagnoseEtherCat(args),
                "upsert_st_pou" => HandleTransactionalAction("upsert_st_pou", args),
                "delete_pou" => HandleTransactionalAction("delete_pou", args),
                "rename_pou" => HandleTransactionalAction("rename_pou", args),
                "import_library" => HandleTransactionalAction("import_library", args),
                "configure_motion_axes" => HandleTransactionalAction("configure_motion_axes", args),
                "configure_hardware" => HandleTransactionalAction("configure_hardware", args),
                "prepare_edit" => HandlePrepareEdit(args),
                "apply_edit" => HandleApplyEdit(args),
                "cancel_edit" => HandleCancelEdit(args),
                "restore_backup" => HandleRestoreBackup(args),
                "search_instructions" => HandleSearchInstructions(args),
                "export_hmi_tags" => HandleExportHmiTags(args),
                "export_hmi_variables" => HandleExportHmiVariables(args),
                "diff_project" => HandleDiffProject(args),
                "verify_project" => HandleVerifyProject(args),
                "review_project" => HandleReviewProject(args),
                "compile_project" => HandleCompileProject(args),
                "build_project" => HandleBuildProject(args),
                _ => new { ok = false, error = $"Unknown worker action '{action}'." }
            };
        }
        catch (Exception ex)
        {
            var err = new JsonObject
            {
                ["ok"] = false,
                ["action"] = action,
                ["error"] = ex.Message,
                ["interceptedDialogs"] = JsonSerializer.SerializeToNode(InterceptedMessageBoxes.ToArray(), Program.WireJson)
            };
            if (ex is ToolErrorException toolErr) err["code"] = toolErr.Code;
            return err;
        }
        finally
        {
            try { Environment.CurrentDirectory = AutoShopDir; } catch { }
        }
    }

    // =========================================================================
    // 1. DOCTOR & MODEL CATALOG
    // =========================================================================

    private object HandleDoctor()
    {
        string stLangExe = Path.Combine(AutoShopDir, "Bin", "STLang", "StLang.exe");
        string lldExe = Path.Combine(AutoShopDir, "Bin", "ld.lld.exe");
        var catalog = HcpProjectXml.LoadModelCatalog(AutoShopDir);

        return new
        {
            ok = true,
            autoShopDir = AutoShopDir,
            autoShopVersion = AutoShopVersion,
            processArchitecture = "x86",
            zeroGuiHeadlessReady = true,
            loadedDlls = _dllLoadStatus,
            stToolchain = new
            {
                stLangCompilerPresent = File.Exists(stLangExe),
                lldLinkerPresent = File.Exists(lldExe),
                sysDataTypeDefPresent = File.Exists(Path.Combine(AutoShopDir, "xml", "SysDataTypeDef.xml")),
                sysVarDefPresent = File.Exists(Path.Combine(AutoShopDir, "xml", "SysVarDef.xml"))
            },
            supportedModelsSummary = new
            {
                totalModels = catalog.Count,
                h530ArchitectureModels = catalog.Count(m => m.IsH530Architecture),
                h123uArchitectureModels = catalog.Count(m => !m.IsH530Architecture),
                series = catalog.Select(m => m.SeriesName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            }
        };
    }

    private object HandleListModels(JsonElement args)
    {
        string? seriesFilter = GetStr(args, "series");
        string? archFilter = GetStr(args, "architecture");
        string? query = GetStr(args, "query");

        IEnumerable<PlcModelDescriptor> items = HcpProjectXml.LoadModelCatalog(AutoShopDir);

        if (!string.IsNullOrWhiteSpace(seriesFilter))
        {
            items = items.Where(m =>
                m.SeriesName.Contains(seriesFilter, StringComparison.OrdinalIgnoreCase) ||
                m.GcmModal.StartsWith(seriesFilter, StringComparison.OrdinalIgnoreCase) ||
                m.DisplayAlias.StartsWith(seriesFilter, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(archFilter))
        {
            bool wantH530 = archFilter.Contains("530", StringComparison.OrdinalIgnoreCase) ||
                            archFilter.Contains("H5U", StringComparison.OrdinalIgnoreCase) ||
                            archFilter.Contains("EASY", StringComparison.OrdinalIgnoreCase);
            items = items.Where(m => m.IsH530Architecture == wantH530);
        }

        if (!string.IsNullOrWhiteSpace(query))
        {
            items = items.Where(m =>
                m.DisplayAlias.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                m.GcmModal.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                m.SeriesName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                m.Description.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        var list = items.Select(m => new
        {
            series = m.SeriesName,
            model = m.DisplayAlias,
            gcmModal = m.GcmModal,
            hardwareFile = m.HardwareFile,
            architecture = m.IsH530Architecture ? "H530" : "H123U",
            supportsStAndFb = m.IsH530Architecture,
            defaultCapabilitySteps = m.DefaultCapabilitySteps,
            description = m.Description
        }).ToList();

        return new
        {
            ok = true,
            count = list.Count,
            models = list
        };
    }

    // =========================================================================
    // 2. HCPP CONTAINER UNPACK / PACK
    // =========================================================================

    private static object HandleUnpackHcpp(JsonElement args)
    {
        string hcppPath = RequireStr(args, "hcppPath");
        string? outDir = GetStr(args, "outputDir");
        if (string.IsNullOrWhiteSpace(outDir))
        {
            string fullHcpp = Path.GetFullPath(hcppPath);
            outDir = Path.Combine(Path.GetDirectoryName(fullHcpp) ?? Directory.GetCurrentDirectory(),
                Path.GetFileNameWithoutExtension(fullHcpp) + "_unpacked");
        }

        var entries = HcppContainer.Unpack(hcppPath, outDir!, out string? mainHcp, out ushort ver, out uint crc);
        return new
        {
            ok = true,
            hcppPath = Path.GetFullPath(hcppPath),
            outputDir = Path.GetFullPath(outDir!),
            hcpPath = mainHcp,
            containerVersion = $"0x{ver:X4}",
            crc32 = $"0x{crc:X8}",
            fileCount = entries.Count,
            files = entries
        };
    }

    private static object HandlePackHcpp(JsonElement args)
    {
        string projectPath = RequireStr(args, "projectPath");
        string projDir = Directory.Exists(projectPath)
            ? Path.GetFullPath(projectPath)
            : (Path.GetDirectoryName(Path.GetFullPath(projectPath)) ?? Directory.GetCurrentDirectory());

        string? outHcpp = GetStr(args, "outputPath");
        if (string.IsNullOrWhiteSpace(outHcpp))
        {
            string? hcp = Directory.GetFiles(projDir, "*.hcp", SearchOption.TopDirectoryOnly).FirstOrDefault();
            string stem = hcp != null ? Path.GetFileNameWithoutExtension(hcp) : Path.GetFileName(projDir);
            outHcpp = Path.Combine(Path.GetDirectoryName(projDir) ?? projDir, stem + ".hcpp");
        }

        ushort containerVer = 0x0300;
        string? verStr = GetStr(args, "containerVersion");
        if (!string.IsNullOrWhiteSpace(verStr))
        {
            string vs = verStr!.Trim();
            if (vs.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
                ushort.TryParse(vs[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort parsedHex))
                containerVer = parsedHex;
            else if (ushort.TryParse(vs, NumberStyles.Integer, CultureInfo.InvariantCulture, out ushort parsedDec))
                containerVer = parsedDec;
        }

        var summary = HcppContainer.Pack(projDir, outHcpp!, containerVer);
        return new
        {
            ok = true,
            projectDir = projDir,
            hcppPath = summary.HcppPath,
            containerVersion = $"0x{summary.Version:X4}",
            fileSize = summary.FileSize,
            entryCount = summary.EntryCount,
            crc32 = $"0x{summary.Crc32:X8}"
        };
    }

    // =========================================================================
    // 3. CLEAN FROM-SCRATCH PROJECT CREATION
    // =========================================================================

    private object HandleCreateProject(JsonElement args)
    {
        string projectPath = RequireStr(args, "projectPath");
        string requestedModel = GetStr(args, "model") ?? "H5U";
        string description = GetStr(args, "description") ?? "";
        bool? packOverride = GetNullableBool(args, "packHcpp");
        string? initialMainIl = GetStr(args, "mainLadderIl");

        // Task book §3.4(3): create_project (writeMode=newProject) only creates into a target that does
        // not exist or is empty. It is never a channel for overwriting an existing source project.
        NewProjectTargetProbe target = NewProjectTargetRules.Probe(projectPath);
        if (!target.IsClear)
        {
            var existing = new JsonArray();
            foreach (string p in target.ExistingPaths()) existing.Add(p);
            return new JsonObject
            {
                ["ok"] = false,
                ["code"] = TransactionCodes.OutputExists,
                ["error"] = $"OUTPUT_EXISTS: create_project (writeMode=newProject) only creates into a new or empty target, but '{target.TargetDir}' already contains project content ({string.Join("; ", target.ExistingPaths())}). Nothing was created. Use the transactional edit tools (or build_project with confirm=true) for an existing project, or choose a new project path.",
                ["tool"] = "create_project",
                ["writeMode"] = "newProject",
                ["target"] = new JsonObject
                {
                    ["projectPath"] = target.InputPath,
                    ["targetDir"] = target.TargetDir,
                    ["targetFileExists"] = target.TargetFileExists,
                    ["targetDirExists"] = target.TargetDirExists,
                    ["targetDirEmpty"] = target.TargetDirEmpty,
                    ["workDirExists"] = target.WorkDirExists,
                    ["workDirEmpty"] = target.WorkDirEmpty,
                    ["existingPaths"] = existing
                },
                ["sourceUntouched"] = true
            };
        }

        PlcModelDescriptor model = HcpProjectXml.ResolveModel(AutoShopDir, requestedModel);
        ProjectWorkspaceContext ws = HcppContainer.ResolveWorkspace(projectPath, isCreate: true, packHcppOverride: packOverride);

        CreateCleanProjectOnDisk(ws, model, description, initialMainIl);
        HcppPackSummary? packed = ws.CommitIfNeeded();

        return new JsonObject
        {
            ["ok"] = true,
            ["writeMode"] = "newProject",
            ["declaredScope"] = new JsonObject
            {
                ["kind"] = "newProject",
                ["targetDir"] = ws.ProjectDir,
                ["hcpPath"] = ws.HcpPath,
                ["hcppPath"] = packed?.HcppPath,
                ["preExistingContent"] = false
            },
            ["projectName"] = ws.ProjectName,
            ["hcpPath"] = ws.HcpPath,
            ["projectDir"] = ws.ProjectDir,
            ["hcppPath"] = packed?.HcppPath,
            ["hcppSize"] = packed?.FileSize,
            ["model"] = new JsonObject
            {
                ["requested"] = requestedModel,
                ["resolvedAlias"] = model.DisplayAlias,
                ["gcmModal"] = model.GcmModal,
                ["hardwareFile"] = model.HardwareFile,
                ["architecture"] = model.IsH530Architecture ? "H530" : "H123U",
                ["capabilitySteps"] = model.DefaultCapabilitySteps
            }
        };
    }

    private void CreateCleanProjectOnDisk(ProjectWorkspaceContext ws, PlcModelDescriptor model, string description, string? initialMainIl)
    {
        Directory.CreateDirectory(ws.ProjectDir);
        Directory.CreateDirectory(Path.Combine(ws.ProjectDir, "Compile"));
        SetArchitectureFlag(model.IsH530Architecture);
        SetProjectEncodingAndAuth("GB2312", "");

        string hwDllFullPath = Path.Combine(AutoShopDir, "device", model.HardwareFile);
        var (hwQ, insQ, _) = InitHardwareAndInstructionQueryers(hwDllFullPath);

        IntPtr dmcBoot = CreateDataManageCenter(ws.HcpPath, hwDllFullPath);
        ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, IntPtr, IntPtr, void>)GetVSlot(dmcBoot, 5))(dmcBoot, hwQ, insQ, IntPtr.Zero);

        string gdtPath = Path.Combine(ws.ProjectDir, "VarList.gdt");
        string gdtxPath = Path.Combine(ws.ProjectDir, "ElemBitComm.gdtx");
        string sdtPath = Path.Combine(ws.ProjectDir, "Config.sdt");
        string crsPath = Path.Combine(ws.ProjectDir, "CrossTable.crs");
        string devPath = Path.Combine(ws.ProjectDir, "DeviceTable.dev");
        string esiPath = Path.Combine(ws.ProjectDir, "ElemUseInfo.esi");
        string monPath = Path.Combine(ws.ProjectDir, "MAIN.mon");
        string portPath = Path.Combine(ws.ProjectDir, "PortConfig.cfg");

        fixed (char* pSdt = sdtPath) ((delegate* unmanaged[Thiscall]<IntPtr, char*, int, int>)GetVSlot(dmcBoot, 17))(dmcBoot, pSdt, 1);
        fixed (char* pGdt = gdtPath) ((delegate* unmanaged[Thiscall]<IntPtr, char*, int>)GetVSlot(dmcBoot, 35))(dmcBoot, pGdt);
        fixed (char* pEsi = esiPath) ((delegate* unmanaged[Thiscall]<IntPtr, char*, int>)GetVSlot(dmcBoot, 36))(dmcBoot, pEsi);

        IntPtr pGdtxObj = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr>)GetVSlot(dmcBoot, 26))(dmcBoot);
        if (pGdtxObj != IntPtr.Zero) BaseDataSave(pGdtxObj, gdtxPath);
        IntPtr pCrsObj = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr>)GetVSlot(dmcBoot, 18))(dmcBoot);
        if (pCrsObj != IntPtr.Zero) BaseDataSave(pCrsObj, crsPath);
        IntPtr pDevObj = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr>)GetVSlot(dmcBoot, 21))(dmcBoot);
        if (pDevObj != IntPtr.Zero)
            BaseDataSave(pDevObj, devPath);
        else if (!model.IsH530Architecture && !File.Exists(devPath))
            File.WriteAllBytes(devPath, DefaultH123UDeviceTableBytes);

        if (model.IsH530Architecture)
        {
            // H530 monitor tables use the CH530ElemMonItem serialization. Slot 25 of the element
            // manager only produces the legacy H123U CElemMonItem object, which makes AutoShop
            // fail/crash when the default monitor table (变量监控表 -> MAIN) is opened, so write
            // the native H530 empty-table payload instead.
            File.WriteAllBytes(monPath, ProjectDefaultAssets.H530DefaultMainMon);
        }
        else
        {
            IntPtr pMonObj = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr>)GetVSlot(_elemMgr, 25))(_elemMgr);
            if (pMonObj != IntPtr.Zero) BaseDataSave(pMonObj, monPath);
        }
        IntPtr pPortObj = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr>)GetVSlot(_elemMgr, 22))(_elemMgr);
        if (pPortObj != IntPtr.Zero) BaseDataSave(pPortObj, portPath);

        if (model.IsH530Architecture)
        {
            if (_fnGetSysResFactory != null)
            {
                IntPtr pSysFac = _fnGetSysResFactory();
                if (pSysFac != IntPtr.Zero)
                {
                    var fnNewVarTbl = (delegate* unmanaged[Thiscall]<IntPtr, int, IntPtr>)GetVSlot(pSysFac, 1);
                    BaseDataSave(fnNewVarTbl(pSysFac, 1), Path.Combine(ws.ProjectDir, "功能块实例.fbi"));
                    BaseDataSave(fnNewVarTbl(pSysFac, 1), Path.Combine(ws.ProjectDir, "FCInstTbl.fci"));
                }
            }

            // Bootstrap IH530SysResMgr to initialize clean MainVar.gvt and varid.vid
            _fnReleaseSysRes();
            string bootXmlPath = ws.HcpPath + ".boot.xml";
            var bootDoc = new XDocument(
                new XDeclaration("1.0", "UTF-16", null),
                new XElement("project",
                    HcpProjectXml.MakeFileNode(1, 47, 3, "功能块实例", "功能块实例.fbi", -1),
                    HcpProjectXml.MakeFileNode(2, 59, 3, "FCInstTbl", "FCInstTbl.fci", -1)));
            File.WriteAllText(bootXmlPath, bootDoc.ToString(), Encoding.Unicode);

            MfcCListHeader bootList = LoadNativeFileListFromPlainXml(bootXmlPath);
            File.Delete(bootXmlPath);

            Directory.SetCurrentDirectory(ws.ProjectDir);
            if (_fnSetGcmModal != null) _fnSetGcmModal(MakeByValCStringW(model.GcmModal));
            _fnInitSysRes(
                (IntPtr)(&bootList),
                MakeByValCStringW(hwDllFullPath),
                MakeByValCStringW(Path.Combine(AutoShopDir, "xml", "SysDataTypeDef.xml")),
                MakeByValCStringW(Path.Combine(AutoShopDir, "xml", "SysVarDef.xml")),
                MakeByValCStringW(ws.ProjectDir),
                1u,
                MakeByValCStringW(model.GcmModal),
                1,
                1);

            ApplyGcmAddrRange(hwQ);
            IntPtr pGvt = _fnLoadVarTbl(MakeByValCStringW("MainVar"));
            CommitH530GlobalVarTable(pGvt, Path.Combine(ws.ProjectDir, "MainVar.gvt"));
        }

        if (model.IsH530Architecture)
            CopySystemLibraryFilesToProject(ws.ProjectDir);

        // Write clean encrypted .hcp with current AutoShop version history so V4.12 opens cleanly with zero lower-version backup warning
        XDocument hcpDoc = HcpProjectXml.CreateCleanProjectDocument(model, description, AutoShopVersion, projectName: ws.ProjectName);
        HcpProjectXml.SaveHcp(hcpDoc, ws.HcpPath);

        // Write initial MAIN.LD (default minimal valid network if none supplied)
        string mainIl = string.IsNullOrWhiteSpace(initialMainIl)
            ? "// 主程序初始化网络\nLD M8000\nOUT M8000"
            : NormalizeIlLineEndings(initialMainIl!);
        if (!model.IsH530Architecture && string.IsNullOrWhiteSpace(initialMainIl))
            mainIl = "// 主程序初始化网络\nLD M8000\nOUT M0";

        ConvertIlAndSaveLd(ws, hcpDoc, model.IsH530Architecture, Path.Combine(ws.ProjectDir, "MAIN.LD"), mainIl);
    }

    // Copy the system library artifacts registered in .hcp (see HcpProjectXml.H530SystemLibraryFiles) into the new
    // project folder so it matches the layout of IDE-created projects. Best-effort: records alone are enough for the
    // headless compiler; missing source folders are skipped silently.
    private void CopySystemLibraryFilesToProject(string projectDir)
    {
        string[] sourceDirs =
        {
            Path.Combine(AutoShopDir, "UpLoad"),
            Path.Combine(AutoShopDir, "临时工程"),
        };
        foreach (var lib in HcpProjectXml.H530SystemLibraryFiles)
        {
            string dest = Path.Combine(projectDir, lib.FileName);
            if (File.Exists(dest)) continue;
            foreach (string dir in sourceDirs)
            {
                string src = Path.Combine(dir, lib.FileName);
                if (!File.Exists(src)) continue;
                try
                {
                    File.Copy(src, dest, overwrite: false);
                    break;
                }
                catch
                {
                    // Locked or unreadable source (e.g. IDE temp project in use) - fall through to next candidate.
                }
            }
        }
    }

    // =========================================================================
    // 4. INSPECT PROJECT
    // =========================================================================

    private object HandleInspectProject(JsonElement args)
    {
        string projectPath = RequireStr(args, "projectPath");
        bool includeCode = GetBool(args, "includePouSource", defaultValue: true);
        ProjectWorkspaceContext ws = HcppContainer.ResolveReadOnly(projectPath);

        XDocument doc = HcpProjectXml.LoadHcp(ws.HcpPath);
        bool isH530 = HcpProjectXml.IsH530Document(doc);
        string modal = doc.Root?.Element("GCMModal")?.Value?.Trim() ?? "";
        string hwDll = doc.Root?.Element("HardwareFile")?.Value?.Trim() ?? "";
        int capability = int.TryParse(doc.Root?.Element("Capbility")?.Value, out int cap) ? cap : 0;
        string projDesc = doc.Root?.Element("ProjectDesc")?.Value ?? "";

        using var session = OpenProjectSession(ws, doc, isH530);

        var fileRecords = HcpProjectXml.GetFileRecords(doc);
        var pous = new List<object>();
        var structs = new List<object>();
        var enums = new List<object>();
        var libraries = new List<string>();

        foreach (HcpFileRecord rec in fileRecords)
        {
            string fullFile = Path.Combine(ws.ProjectDir, rec.FileName);
            if (rec.FileType == 1 && rec.FileName.EndsWith(".LD", StringComparison.OrdinalIgnoreCase))
            {
                string? il = null;
                if (includeCode && File.Exists(fullFile))
                    il = DecompileLdToIl(session, fullFile);

                pous.Add(new
                {
                    name = rec.Caption,
                    fileName = rec.FileName,
                    language = "LD",
                    kind = rec.ProgType == 0 ? "MAIN" : (rec.ProgType == 1 ? "SBR" : (rec.ProgType == 2 ? "INT" : $"TYPE_{rec.ProgType}")),
                    pouId = rec.PouId,
                    timerMs = rec.ProgType == 2 ? rec.TimerMs : (int?)null,
                    exists = File.Exists(fullFile),
                    sizeBytes = File.Exists(fullFile) ? new FileInfo(fullFile).Length : 0,
                    il
                });
            }
            else if (rec.FileType == 80 && rec.FileName.EndsWith(".ST", StringComparison.OrdinalIgnoreCase))
            {
                string? code = null;
                if (includeCode && File.Exists(fullFile))
                    code = ReadStFileText(fullFile);

                pous.Add(new
                {
                    name = rec.Caption,
                    fileName = rec.FileName,
                    language = "ST",
                    kind = rec.ProgType == 2 ? "INT" : "SBR",
                    pouId = rec.PouId,
                    timerMs = rec.ProgType == 2 ? rec.TimerMs : (int?)null,
                    exists = File.Exists(fullFile),
                    sizeBytes = File.Exists(fullFile) ? new FileInfo(fullFile).Length : 0,
                    code
                });
            }
            else if (rec.FileType is 81 or 45 && rec.FileName.EndsWith(".FB", StringComparison.OrdinalIgnoreCase))
            {
                object fbDetails = ReadH530UdDetails(session, rec.Caption, isFc: false, includeCode);
                pous.Add(new
                {
                    name = rec.Caption,
                    fileName = rec.FileName,
                    language = rec.FileType == 81 ? "ST" : "LD",
                    kind = "FB",
                    pouId = rec.PouId,
                    exists = File.Exists(fullFile),
                    sizeBytes = File.Exists(fullFile) ? new FileInfo(fullFile).Length : 0,
                    details = fbDetails
                });
            }
            else if (rec.FileType is 82 or 46 && rec.FileName.EndsWith(".FC", StringComparison.OrdinalIgnoreCase))
            {
                object fcDetails = ReadH530UdDetails(session, rec.Caption, isFc: true, includeCode);
                pous.Add(new
                {
                    name = rec.Caption,
                    fileName = rec.FileName,
                    language = rec.FileType == 82 ? "ST" : "LD",
                    kind = "FC",
                    pouId = rec.PouId,
                    exists = File.Exists(fullFile),
                    sizeBytes = File.Exists(fullFile) ? new FileInfo(fullFile).Length : 0,
                    details = fcDetails
                });
            }
            else if (rec.FileType == 31 && rec.FileName.EndsWith(".stru", StringComparison.OrdinalIgnoreCase))
            {
                structs.Add(ReadH530StructDetails(rec.Caption));
            }
            else if (rec.FileType == 89 && rec.FileName.EndsWith(".enum", StringComparison.OrdinalIgnoreCase))
            {
                enums.Add(ReadH530EnumDetails(rec.Caption));
            }
            else if (rec.FileType == 48 && rec.FileName.EndsWith(".flib", StringComparison.OrdinalIgnoreCase))
            {
                libraries.Add(rec.FileName);
            }
        }

        object variables = isH530
            ? ReadH530GlobalVariables(doc)
            : ReadH123USymbols(session.Dmc);

        object hardware = HardwareAndMotionConfig.ReadHardwareSummary(ws.ProjectDir, doc);

        var artifacts = Directory.GetFiles(ws.ProjectDir, "*", SearchOption.AllDirectories)
            .Select(f => (Full: f, Rel: Path.GetRelativePath(ws.ProjectDir, f)))
            .Where(x => x.Rel.EndsWith(".prg", StringComparison.OrdinalIgnoreCase) ||
                        x.Rel.StartsWith("Compile" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            .Select(x => new { relativePath = x.Rel, sizeBytes = new FileInfo(x.Full).Length })
            .ToList();

        return new
        {
            ok = true,
            snapshotPath = ws.SnapshotPath, snapshotUtc = ws.SnapshotUtc, warning = ws.SnapshotWarning,
            projectName = ws.ProjectName,
            hcpPath = ws.HcpPath,
            projectDir = ws.ProjectDir,
            sourceHcppPath = ws.SourceHcppPath,
            description = projDesc,
            gcmModal = modal,
            hardwareFile = hwDll,
            architecture = isH530 ? "H530" : "H123U",
            capabilitySteps = capability,
            pouCount = pous.Count,
            pous,
            structCount = structs.Count,
            structs,
            enumCount = enums.Count,
            enums,
            libraries,
            variables,
            hardware,
            compiledArtifacts = artifacts
        };
    }

    // =========================================================================
    // 5. UPSERT STRUCTS (H5U / EASY SERIES)
    // =========================================================================

    private object HandleUpsertStructs(JsonElement args)
    {
        string projectPath = RequireStr(args, "projectPath");
        bool? packOverride = GetNullableBool(args, "packHcpp");
        if (!args.TryGetProperty("structs", out JsonElement structsElem) || structsElem.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("'structs' array is required.");

        ProjectWorkspaceContext ws = HcppContainer.ResolveWorkspace(projectPath, isCreate: false, packHcppOverride: packOverride);
        XDocument doc = HcpProjectXml.LoadHcp(ws.HcpPath);
        if (!HcpProjectXml.IsH530Document(doc))
            throw new InvalidOperationException("Custom IEC STRUCT definitions are only supported on H530-architecture PLCs (H5U / Easy500 / Easy300 / ITU7000).");

        using var session = OpenProjectSession(ws, doc, isH530: true);
        var savedNames = new List<string>();
        // AutoShop 4.12 .stru has no member default-value field: any non-empty member initValue is
        // accepted for caller compatibility but not persisted; report each ignored value in warnings.
        List<string> ignoredInitValueWarnings = StructMemberInitValuePolicy.CollectWarnings(structsElem);

        foreach (JsonElement stItem in structsElem.EnumerateArray())
        {
            string structName = RequireStr(stItem, "name");
            if (!stItem.TryGetProperty("members", out JsonElement memArr) || memArr.ValueKind != JsonValueKind.Array)
                throw new ArgumentException($"Struct '{structName}' requires a 'members' array.");

            IntPtr pStru = _fnLoadStru(MakeByValCStringW(structName));
            if (pStru == IntPtr.Zero)
                throw new InvalidOperationException($"Failed to initialize CH530StructTypeData for '{structName}'.");

            ClearUdMembers(pStru);

            int idx = 0;
            foreach (JsonElement m in memArr.EnumerateArray())
            {
                string mName = RequireStr(m, "name");
                string mType = NormalizeInovanceDataType(GetStr(m, "dataType") ?? "INT");
                // Pass an empty initVal: the native .stru writer has no field for a member default.
                string comment = GetStr(m, "comment") ?? "";
                AddUdMember(pStru, idx++, mName, mType, fbVarKind: -1, initVal: "", comment);
            }

            // 不调用 IH530SysResMgr::OnAddUDType：在已有 UD 类型（结构体）的工程上该 native 调用
            // 以 0xC0000005 崩溃（真实 H6U 工程 0/1/2 成员、中文/ASCII 名必现）；结构体已由
            // BaseDataSave 落盘并在 .hcp 注册，后续进程按 .stru 读取与编译均正常。
            string struFile = structName + ".stru";
            string struPath = Path.Combine(ws.ProjectDir, struFile);
            if (!BaseDataSave(pStru, struPath))
                throw new InvalidOperationException($"Failed to save struct file '{struPath}'.");

            HcpProjectXml.UpsertFileNode(doc, fileType: 31, progType: 3, caption: structName, fileName: struFile, explicitPouId: -1);
            savedNames.Add(structName);
        }

        HcpProjectXml.SaveHcp(doc, ws.HcpPath);
        HcppPackSummary? packed = ws.CommitIfNeeded();

        return new
        {
            ok = true,
            hcpPath = ws.HcpPath,
            hcppPath = packed?.HcppPath,
            upsertedStructCount = savedNames.Count,
            structs = savedNames,
            warnings = ignoredInitValueWarnings
        };
    }

    // =========================================================================
    // 6. UPSERT VARIABLES / SYMBOLS (UNIFIED H530 MainVar.gvt + FBI & H123U VarList.gdt)
    // =========================================================================

    // Native GetVarByName returns null for a few valid global names (observed with i16/i32); scan the
    // target table so an update modifies the existing variable instead of appending a duplicate.
    private IntPtr FindVarInTableByName(IntPtr pGvt, string name)
    {
        IntPtr pInfo = pGvt + 0x34;
        int cnt = ((delegate* unmanaged[Thiscall]<IntPtr, int>)GetVSlot(pInfo, 1))(pInfo);
        for (int i = 0; i < cnt; i++)
        {
            IntPtr pVi = ((delegate* unmanaged[Thiscall]<IntPtr, int, IntPtr>)GetVSlot(pInfo, 2))(pInfo, i);
            if (pVi == IntPtr.Zero) continue;
            string existingName = RawVarInfoStr(pVi, 1);
            if (string.Equals(existingName, name, StringComparison.OrdinalIgnoreCase))
                return pVi - 0x04;
        }
        return IntPtr.Zero;
    }

    private object HandleUpsertVariables(JsonElement args)
    {
        string projectPath = RequireStr(args, "projectPath");
        bool? packOverride = GetNullableBool(args, "packHcpp");
        if (!args.TryGetProperty("variables", out JsonElement varsElem) || varsElem.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("'variables' array is required.");

        ProjectWorkspaceContext ws = HcppContainer.ResolveWorkspace(projectPath, isCreate: false, packHcppOverride: packOverride);
        XDocument doc = HcpProjectXml.LoadHcp(ws.HcpPath);
        bool isH530 = HcpProjectXml.IsH530Document(doc);

        using var session = OpenProjectSession(ws, doc, isH530);
        var upserted = new List<object>();

        if (isH530)
        {
            string defaultTableName = Path.GetFileNameWithoutExtension((GetStr(args, "tableName") ?? "MainVar").Trim());
            if (string.IsNullOrWhiteSpace(defaultTableName)) defaultTableName = "MainVar";

            var knownFbTypes = HcpProjectXml.GetFileRecords(doc)
                .Where(r => r.FileType is 81 or 45)
                .Select(r => r.Caption)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var loadedTables = new Dictionary<string, IntPtr>(StringComparer.OrdinalIgnoreCase);
            var dirtyTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            IntPtr GetOrLoadTable(string tblName)
            {
                string stem = Path.GetFileNameWithoutExtension(tblName.Trim());
                if (string.IsNullOrWhiteSpace(stem)) stem = "MainVar";
                if (!loadedTables.TryGetValue(stem, out IntPtr pTbl))
                {
                    pTbl = _fnLoadVarTbl(MakeByValCStringW(stem));
                    if (pTbl == IntPtr.Zero)
                        throw new InvalidOperationException($"Failed to load/create global variable table '{stem}.gvt'.");
                    loadedTables[stem] = pTbl;
                    HcpProjectXml.UpsertFileNode(doc, fileType: 30, progType: 3, caption: stem, fileName: stem + ".gvt", explicitPouId: -1);
                }
                dirtyTables.Add(stem);
                return pTbl;
            }

            // Ensure default target table exists even if array is empty
            GetOrLoadTable(defaultTableName);

            bool anyFbInstances = false;
            IntPtr pBitComm = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr>)GetVSlot(session.Dmc, 26))(session.Dmc);
            bool anyBitComm = false;

            foreach (JsonElement v in varsElem.EnumerateArray())
            {
                string vName = RequireStr(v, "name");
                string vType = NormalizeInovanceDataType(GetStr(v, "dataType") ?? "INT");
                string tblName = Path.GetFileNameWithoutExtension((GetStr(v, "tableName") ?? defaultTableName).Trim());
                if (string.IsNullOrWhiteSpace(tblName)) tblName = defaultTableName;
                string alias = (GetStr(v, "softElem") ?? GetStr(v, "address") ?? "").Trim();
                bool retain = GetBool(v, "retain", defaultValue: false);
                string initVal = NormalizeBoolInitValue(vType, GetStr(v, "initValue") ?? "");
                string comment = GetStr(v, "comment") ?? "";

                string baseTypeForFbCheck = vType.Contains('[') ? vType[..vType.IndexOf('[')] : vType;
                bool isFbInstance = GetBool(v, "isFbInstance", defaultValue: false) ||
                                    knownFbTypes.Contains(baseTypeForFbCheck);

                if (isFbInstance)
                {
                    IntPtr pInst = _fnCreateFbInst(MakeByValCStringW(vType), MakeByValCStringW(vName));
                    if (pInst != IntPtr.Zero && !string.IsNullOrEmpty(comment))
                    {
                        IntPtr pInstVi = pInst + 0x04;
                        ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, void>)GetVSlot(pInstVi, 4))(pInstVi, MakeByValCStringW(comment));
                    }
                    anyFbInstances = true;
                    upserted.Add(new { name = vName, dataType = vType, kind = "FB_INSTANCE", comment });
                    continue;
                }

                IntPtr pGvt = GetOrLoadTable(tblName);
                IntPtr pV = _fnGetVarByName != null ? _fnGetVarByName(MakeByValCStringW(vName)) : IntPtr.Zero;
                if (pV == IntPtr.Zero)
                    pV = FindVarInTableByName(pGvt, vName);
                if (pV == IntPtr.Zero)
                {
                    pV = _fnAddVar2Table(MakeByValCStringW(vName), MakeByValCStringW(vType), pGvt);
                }
                else
                {
                    int dt = _fnGetDataTypeByName(MakeByValCStringW(vType));
                    IntPtr pViExisting = pV + 0x04;
                    ((delegate* unmanaged[Thiscall]<IntPtr, int, IntPtr, void>)GetVSlot(pViExisting, 22))(pViExisting, dt, MakeByValCStringW(vType));
                }

                if (pV == IntPtr.Zero)
                    throw new InvalidOperationException($"Failed to add or update global variable '{vName}' of type '{vType}'. Ensure struct/enum type is defined first.");

                IntPtr pVi = pV + 0x04;
                if (!string.IsNullOrEmpty(alias))
                {
                    AssignCStringW(pV + 0x30, alias);
                    if (_fnUpdateVar2Alias != null)
                        _fnUpdateVar2Alias(pV);
                }

                if (!string.IsNullOrEmpty(initVal))
                    ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, void>)GetVSlot(pVi, 6))(pVi, MakeByValCStringW(initVal));

                int attr = retain ? 2 : 1;
                ((delegate* unmanaged[Thiscall]<IntPtr, int, void>)GetVSlot(pVi, 10))(pVi, attr);

                if (!string.IsNullOrEmpty(comment))
                {
                    ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, void>)GetVSlot(pVi, 4))(pVi, MakeByValCStringW(comment));
                    if (!string.IsNullOrEmpty(alias) && pBitComm != IntPtr.Zero)
                    {
                        UpsertBitComment(pBitComm, alias, comment);
                        anyBitComm = true;
                    }
                }

                upserted.Add(new { tableName = tblName, name = vName, dataType = vType, softElem = alias, retain, initValue = initVal, comment });
            }

            if (anyFbInstances)
            {
                IntPtr pFbiTbl = _fnGetFbInstTbl();
                if (pFbiTbl != IntPtr.Zero)
                    BaseDataSave(pFbiTbl, Path.Combine(ws.ProjectDir, "功能块实例.fbi"));
            }

            if (anyBitComm && pBitComm != IntPtr.Zero)
                BaseDataSave(pBitComm, Path.Combine(ws.ProjectDir, "ElemBitComm.gdtx"));

            CommitH530VarTables(ws.ProjectDir, doc, dirtyTables);
        }
        else
        {
            // H123U (H3U / H2U / H1U): VarList.gdt device symbol & comment table
            IntPtr gvtList = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr>)GetVSlot(session.Dmc, 19))(session.Dmc);
            if (gvtList == IntPtr.Zero)
                throw new InvalidOperationException("Failed to access H123U CGVTList symbol table.");

            var fnGetSize = (delegate* unmanaged[Thiscall]<IntPtr, int>)GetVSlot(gvtList, 13);
            var fnGetAt = (delegate* unmanaged[Thiscall]<IntPtr, int, IntPtr>)GetVSlot(gvtList, 14);
            var fnInsertAt = (delegate* unmanaged[Thiscall]<IntPtr, int, IntPtr, int, void>)GetVSlot(gvtList, 17);
            var fnCreateGvtItem = (delegate* unmanaged[Thiscall]<IntPtr, IntPtr>)GetVSlot(_pubMgr, 6);

            foreach (JsonElement v in varsElem.EnumerateArray())
            {
                string symName = GetStr(v, "name") ?? "";
                string addr = (GetStr(v, "softElem") ?? GetStr(v, "address") ?? "").Trim().ToUpperInvariant();
                string comment = GetStr(v, "comment") ?? "";
                if (string.IsNullOrEmpty(addr) && string.IsNullOrEmpty(symName))
                    throw new ArgumentException("H3U/H2U/H1U symbol entry requires 'softElem'/'address' (e.g. 'X0', 'Y0', 'M10', 'D100') and/or 'name'.");

                IntPtr targetItem = IntPtr.Zero;
                int count = fnGetSize(gvtList);
                for (int i = 0; i < count; i++)
                {
                    IntPtr item = fnGetAt(gvtList, i);
                    if (item == IntPtr.Zero) continue;
                    string exName = CallCStringGetter(item, 7);
                    string exAddr = CallCStringGetter(item, 8);
                    if ((!string.IsNullOrEmpty(addr) && string.Equals(exAddr, addr, StringComparison.OrdinalIgnoreCase)) ||
                        (!string.IsNullOrEmpty(symName) && string.Equals(exName, symName, StringComparison.OrdinalIgnoreCase)))
                    {
                        targetItem = item;
                        break;
                    }
                }

                if (targetItem == IntPtr.Zero)
                {
                    targetItem = fnCreateGvtItem(_pubMgr);
                    SetItemWStr(targetItem, 11, symName);
                    SetItemWStr(targetItem, 12, addr);
                    SetItemWStr(targetItem, 13, comment);
                    fnInsertAt(gvtList, fnGetSize(gvtList), targetItem, 1);
                }
                else
                {
                    if (!string.IsNullOrEmpty(symName)) SetItemWStr(targetItem, 11, symName);
                    if (!string.IsNullOrEmpty(addr)) SetItemWStr(targetItem, 12, addr);
                    SetItemWStr(targetItem, 13, comment);
                }

                upserted.Add(new { name = symName, softElem = addr, comment });
            }

            string gdtPath = Path.Combine(ws.ProjectDir, "VarList.gdt");
            fixed (char* pGdt = gdtPath)
                ((delegate* unmanaged[Thiscall]<IntPtr, char*, int>)GetVSlot(session.Dmc, 35))(session.Dmc, pGdt);
        }

        HcpProjectXml.SaveHcp(doc, ws.HcpPath);
        HcppPackSummary? packed = ws.CommitIfNeeded();

        return new
        {
            ok = true,
            architecture = isH530 ? "H530" : "H123U",
            hcpPath = ws.HcpPath,
            hcppPath = packed?.HcppPath,
            upsertedCount = upserted.Count,
            variables = upserted
        };
    }

    // =========================================================================
    // 7. WRITE LADDER IL (MULTI-BRANCH LD/ORB/ANB/MPS/MRD/MPP/CALL/CALL_FB)
    // =========================================================================

    private object HandleWriteLadderIl(JsonElement args)
    {
        string projectPath = RequireStr(args, "projectPath");
        string pouName = (GetStr(args, "pouName") ?? "MAIN").Trim();
        string stem = Path.GetFileNameWithoutExtension(pouName);
        string pouKind = (GetStr(args, "pouKind") ?? GetStr(args, "kind") ?? (
            stem.Equals("MAIN", StringComparison.OrdinalIgnoreCase) ? "MAIN" :
            stem.StartsWith("INT_", StringComparison.OrdinalIgnoreCase) ? "INT" :
            stem.StartsWith("FB_", StringComparison.OrdinalIgnoreCase) ? "FB" :
            stem.StartsWith("FC_", StringComparison.OrdinalIgnoreCase) ? "FC" : "SBR"
        )).Trim().ToUpperInvariant();
        bool? packOverride = GetNullableBool(args, "packHcpp");
        string combinedIl = ExtractCombinedIlFromArgs(args);

        ProjectWorkspaceContext ws = HcppContainer.ResolveWorkspace(projectPath, isCreate: false, packHcppOverride: packOverride);
        XDocument doc = HcpProjectXml.LoadHcp(ws.HcpPath);
        bool isH530 = HcpProjectXml.IsH530Document(doc);

        // LD-language Function Block (.FB, FileType=45) or Function (.FC, FileType=46) on H530
        if (pouKind is "FB" or "FC")
        {
            if (!isH530)
                throw new InvalidOperationException($"Ladder {pouKind} blocks are only supported on H530-architecture PLCs (H5U / Easy500 / Easy300 / ITU7000).");
            JsonElement? paramArr = args.TryGetProperty("parameters", out var pA) ? pA : (args.TryGetProperty("variables", out var vA) ? vA : null);
            return UpsertH530FunctionOrFbCore(ws, doc, stem, pouKind, language: "LD", stCode: null, ladderIl: combinedIl, parametersArr: paramArr, allowReplaceParameters: GetBool(args, "replaceParameters", defaultValue: false));
        }

        bool isMain = pouKind == "MAIN" || stem.Equals("MAIN", StringComparison.OrdinalIgnoreCase);
        bool isInt = pouKind == "INT";
        string fileName = isMain ? "MAIN.LD" : (stem + ".LD");
        string fullLdPath = Path.Combine(ws.ProjectDir, fileName);

        int? resolvedIntEventId = null;
        int? resolvedTimerMs = null;

        if (!isMain)
        {
            if (isInt)
            {
                resolvedIntEventId = InstructionAndHmiCatalog.ResolveInterruptEventId(
                    AutoShopDir, doc, GetStr(args, "interruptEvent"), GetNullableInt(args, "eventId"));
                resolvedTimerMs = GetNullableInt(args, "timerMs") ?? ((isH530 && (resolvedIntEventId.Value & 0xFF00) == 0x0200) || (!isH530 && resolvedIntEventId.Value is >= 26 and <= 28) ? 10 : 0);
                HcpProjectXml.UpsertFileNode(doc, fileType: 1, progType: 2, caption: stem, fileName: fileName, explicitPouId: resolvedIntEventId, timerMs: resolvedTimerMs);
            }
            else
            {
                HcpProjectXml.UpsertFileNode(doc, fileType: 1, progType: 1, caption: stem, fileName: fileName);
            }
            HcpProjectXml.SaveHcp(doc, ws.HcpPath);
        }

        string roundtripIl = ConvertIlAndSaveLd(ws, doc, isH530, fullLdPath, combinedIl);
        HcpProjectXml.SaveHcp(doc, ws.HcpPath);
        HcppPackSummary? packed = ws.CommitIfNeeded();

        return new
        {
            ok = true,
            pouName = isMain ? "MAIN" : stem,
            pouKind = isMain ? "MAIN" : (isInt ? "INT" : "SBR"),
            interruptEventId = resolvedIntEventId,
            timerMs = resolvedTimerMs,
            fileName,
            ldPath = fullLdPath,
            sizeBytes = new FileInfo(fullLdPath).Length,
            roundtripVerified = true,
            decompiledIl = roundtripIl,
            hcpPath = ws.HcpPath,
            hcppPath = packed?.HcppPath
        };
    }

    // =========================================================================
    // 8. READ POU (.LD / .ST / .FB)
    // =========================================================================

    private object HandleReadPou(JsonElement args)
    {
        string projectPath = RequireStr(args, "projectPath");
        string pouName = RequireStr(args, "pouName").Trim();

        ProjectWorkspaceContext ws = HcppContainer.ResolveReadOnly(projectPath);
        XDocument doc = HcpProjectXml.LoadHcp(ws.HcpPath);
        bool isH530 = HcpProjectXml.IsH530Document(doc);

        var rec = HcpProjectXml.GetFileRecords(doc).FirstOrDefault(r =>
            string.Equals(r.Caption, pouName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(r.FileName, pouName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Path.GetFileNameWithoutExtension(r.FileName), pouName, StringComparison.OrdinalIgnoreCase));

        if (rec == null)
            throw new FileNotFoundException($"POU '{pouName}' not found in project '{ws.ProjectName}'.");

        using var session = OpenProjectSession(ws, doc, isH530);
        string fullPath = Path.Combine(ws.ProjectDir, rec.FileName);

        if (rec.FileType == 1 && rec.FileName.EndsWith(".LD", StringComparison.OrdinalIgnoreCase))
        {
            string il = DecompileLdToIl(session, fullPath);
            return new
            {
                ok = true,
                snapshotPath = ws.SnapshotPath, snapshotUtc = ws.SnapshotUtc, warning = ws.SnapshotWarning,
                pouName = rec.Caption,
                fileName = rec.FileName,
                language = "LD",
                kind = rec.ProgType == 0 ? "MAIN" : (rec.ProgType == 2 ? "INT" : "SBR"),
                pouId = rec.PouId,
                timerMs = rec.ProgType == 2 ? rec.TimerMs : (int?)null,
                il
            };
        }

        if (rec.FileType == 80 && rec.FileName.EndsWith(".ST", StringComparison.OrdinalIgnoreCase))
        {
            string code = ReadStFileText(fullPath);
            return new
            {
                ok = true,
                snapshotPath = ws.SnapshotPath, snapshotUtc = ws.SnapshotUtc, warning = ws.SnapshotWarning,
                pouName = rec.Caption,
                fileName = rec.FileName,
                language = "ST",
                kind = rec.ProgType == 2 ? "INT" : "SBR",
                pouId = rec.PouId,
                timerMs = rec.ProgType == 2 ? rec.TimerMs : (int?)null,
                code
            };
        }

        if (rec.FileType is 81 or 45)
        {
            return new
            {
                ok = true,
                snapshotPath = ws.SnapshotPath, snapshotUtc = ws.SnapshotUtc, warning = ws.SnapshotWarning,
                pouName = rec.Caption,
                fileName = rec.FileName,
                language = rec.FileType == 81 ? "ST" : "LD",
                kind = "FB",
                details = ReadH530UdDetails(session, rec.Caption, isFc: false, includeCode: true)
            };
        }

        if (rec.FileType is 82 or 46)
        {
            return new
            {
                ok = true,
                snapshotPath = ws.SnapshotPath, snapshotUtc = ws.SnapshotUtc, warning = ws.SnapshotWarning,
                pouName = rec.Caption,
                fileName = rec.FileName,
                language = rec.FileType == 82 ? "ST" : "LD",
                kind = "FC",
                details = ReadH530UdDetails(session, rec.Caption, isFc: true, includeCode: true)
            };
        }

        if (rec.FileType == 89 && rec.FileName.EndsWith(".enum", StringComparison.OrdinalIgnoreCase))
        {
            return new
            {
                ok = true,
                snapshotPath = ws.SnapshotPath, snapshotUtc = ws.SnapshotUtc, warning = ws.SnapshotWarning,
                pouName = rec.Caption,
                fileName = rec.FileName,
                kind = "ENUM",
                details = ReadH530EnumDetails(rec.Caption)
            };
        }

        if (rec.FileType == 31 && rec.FileName.EndsWith(".stru", StringComparison.OrdinalIgnoreCase))
        {
            return new
            {
                ok = true,
                snapshotPath = ws.SnapshotPath, snapshotUtc = ws.SnapshotUtc, warning = ws.SnapshotWarning,
                pouName = rec.Caption,
                fileName = rec.FileName,
                kind = "STRUCT",
                details = ReadH530StructDetails(rec.Caption)
            };
        }

        throw new NotSupportedException($"Unsupported POU FileType={rec.FileType} for '{rec.FileName}'.");
    }

    // =========================================================================
    // 9. UPSERT ST POU (.ST SUBROUTINE OR .FB FUNCTION BLOCK ON H530)
    // =========================================================================

    private object HandleUpsertStPou(JsonElement args)
    {
        string projectPath = RequireStr(args, "projectPath");
        string pouName = RequireStr(args, "pouName").Trim();
        string stem = Path.GetFileNameWithoutExtension(pouName);
        string pouKind = (GetStr(args, "pouKind") ?? GetStr(args, "kind") ?? (
            stem.StartsWith("FB_", StringComparison.OrdinalIgnoreCase) ? "FB" :
            stem.StartsWith("FC_", StringComparison.OrdinalIgnoreCase) ? "FC" :
            stem.StartsWith("INT_", StringComparison.OrdinalIgnoreCase) ? "INT" : "SBR"
        )).Trim().ToUpperInvariant();
        string rawCode = RequireStr(args, "code");
        var nulAt = StTextNormalization.FindNul(rawCode);
        if (nulAt.HasValue)
            throw new ToolErrorException(TransactionCodes.InvalidArgument,
                $"INVALID_ARGUMENT: ST code contains a NUL character (U+0000) at line {nulAt.Value.Line}, column {nulAt.Value.Column}. " +
                "AutoShop's ST compiler silently truncates code at NUL without reporting an error, so the code was rejected and the project was left unchanged. Remove the NUL character and retry.");
        string code = NormalizeCrLf(rawCode);
        bool? packOverride = GetNullableBool(args, "packHcpp");

        ProjectWorkspaceContext ws = HcppContainer.ResolveWorkspace(projectPath, isCreate: false, packHcppOverride: packOverride);
        XDocument doc = HcpProjectXml.LoadHcp(ws.HcpPath);
        if (!HcpProjectXml.IsH530Document(doc))
            throw new InvalidOperationException("Structured Text (.ST / .FB / .FC) POUs require H530-architecture PLCs (H5U / Easy500 / Easy300 / ITU7000).");

        if (pouKind is "FB" or "FC")
        {
            JsonElement? paramArr = args.TryGetProperty("parameters", out var pA) ? pA : (args.TryGetProperty("variables", out var vA) ? vA : null);
            return UpsertH530FunctionOrFbCore(ws, doc, stem, pouKind, language: "ST", stCode: code, ladderIl: null, parametersArr: paramArr, allowReplaceParameters: GetBool(args, "replaceParameters", defaultValue: false));
        }

        using var session = OpenProjectSession(ws, doc, isH530: true);
        string stFile = stem + ".ST";
        string stPath = Path.Combine(ws.ProjectDir, stFile);
        string? beforeSha256 = ComputePouFileSha256OrNull(stPath);
        HcpFileRecord? priorMain = pouKind == "SBR" &&
            string.Equals(stem, "MAIN", StringComparison.OrdinalIgnoreCase)
            ? HcpProjectXml.GetFileRecords(doc).FirstOrDefault(r => r.ProgType == 0)
            : null;
        string? priorMainSha256 = priorMain != null &&
            !string.Equals(priorMain.FileName, stFile, StringComparison.OrdinalIgnoreCase)
            ? ComputePouFileSha256OrNull(Path.Combine(ws.ProjectDir, priorMain.FileName))
            : null;
        IntPtr pSt = CreateSTData();
        TextDataSetText(pSt, code);
        if (!BaseDataSave(pSt, stPath))
            throw new InvalidOperationException($"Failed to save ST file '{stPath}'.");

        bool isInt = pouKind == "INT";
        int? resolvedIntEventId = null;
        int? resolvedTimerMs = null;
        HcpFileRecord rec;
        if (isInt)
        {
            resolvedIntEventId = InstructionAndHmiCatalog.ResolveInterruptEventId(
                AutoShopDir, doc, GetStr(args, "interruptEvent"), GetNullableInt(args, "eventId"));
            resolvedTimerMs = GetNullableInt(args, "timerMs") ?? ((resolvedIntEventId.Value & 0xFF00) == 0x0200 ? 10 : 0);
            rec = HcpProjectXml.UpsertFileNode(doc, fileType: 80, progType: 2, caption: stem, fileName: stFile, explicitPouId: resolvedIntEventId, timerMs: resolvedTimerMs);
        }
        else
        {
            rec = HcpProjectXml.UpsertFileNode(doc, fileType: 80, progType: 1, caption: stem, fileName: stFile);
        }

        string? replacedFile = null;
        string? replacedFileBeforeSha256 = null;
        if (!isInt && rec.ProgType == 0 && priorMain != null &&
            !string.Equals(priorMain.FileName, stFile, StringComparison.OrdinalIgnoreCase))
        {
            string oldMainPath = Path.Combine(ws.ProjectDir, priorMain.FileName);
            if (File.Exists(oldMainPath))
                File.Delete(oldMainPath);
            replacedFile = priorMain.FileName;
            replacedFileBeforeSha256 = priorMainSha256;
        }

        HcpProjectXml.SaveHcp(doc, ws.HcpPath);
        HcppPackSummary? packedSt = ws.CommitIfNeeded();

        return new
        {
            ok = true,
            pouName = stem,
            pouKind = isInt ? "INT" : "SBR",
            isMainProgram = !isInt && rec.ProgType == 0,
            interruptEventId = resolvedIntEventId,
            timerMs = resolvedTimerMs,
            fileName = stFile,
            filePath = stPath,
            pouId = rec.PouId,
            sizeBytes = new FileInfo(stPath).Length,
            pouFileBeforeSha256 = beforeSha256,
            pouFileAfterSha256 = ComputePouFileSha256OrNull(stPath),
            replacedFile,
            replacedFileBeforeSha256 = replacedFileBeforeSha256,
            hcpNode = new
            {
                id = rec.Id,
                fileType = rec.FileType,
                progType = rec.ProgType,
                caption = rec.Caption,
                fileName = rec.FileName,
                pouId = rec.PouId
            },
            hcpPath = ws.HcpPath,
            hcppPath = packedSt?.HcppPath
        };
    }

    // =========================================================================
    // 10. DELETE POU
    // =========================================================================

    private static object HandleDeletePou(JsonElement args)
    {
        string projectPath = RequireStr(args, "projectPath");
        string pouName = RequireStr(args, "pouName").Trim();
        bool? packOverride = GetNullableBool(args, "packHcpp");

        ProjectWorkspaceContext ws = HcppContainer.ResolveWorkspace(projectPath, isCreate: false, packHcppOverride: packOverride);
        XDocument doc = HcpProjectXml.LoadHcp(ws.HcpPath);

        if (!HcpProjectXml.RemoveFileNode(doc, pouName, out HcpFileRecord? removed) || removed == null)
            return new { ok = false, error = $"POU '{pouName}' not found in project." };

        string fullFile = Path.Combine(ws.ProjectDir, removed.FileName);
        if (File.Exists(fullFile))
            File.Delete(fullFile);

        HcpProjectXml.SaveHcp(doc, ws.HcpPath);
        HcppPackSummary? packed = ws.CommitIfNeeded();

        return new
        {
            ok = true,
            deletedPou = removed.Caption,
            deletedFile = removed.FileName,
            hcpPath = ws.HcpPath,
            hcppPath = packed?.HcppPath
        };
    }

    // =========================================================================
    // 11. NATIVE HEADLESS COMPILE (H530 LLVM StLang + ld.lld & H123U COMPILER)
    // =========================================================================

    private object HandleCompileProject(JsonElement args)
    {
        string projectPath = RequireStr(args, "projectPath");
        // The legacy packHcpp argument is accepted for caller compatibility but has no effect:
        // compilation runs in a temp shadow copy (AutoPackHcpp=false) and the source project or
        // archive is never repacked here (the response always reports hcppPath=null).
        bool keepArtifacts = GetBool(args, "keepArtifacts", defaultValue: false);
        string artifactFolder = CompileArtifactPolicy.DefaultArtifactFolder;
        if (keepArtifacts &&
            !CompileArtifactPolicy.TryNormalizeFolderName(GetStr(args, "artifactFolder"), out artifactFolder, out string? folderError))
            throw new ToolErrorException(TransactionCodes.InvalidArgument, folderError!);

        ProjectWorkspaceContext ws = HcppContainer.ResolveWorkspace(projectPath, isCreate: false, packHcppOverride: false);
        string shadowDir = Path.Combine(Path.GetTempPath(), "InovanceAutoshopCompileShadow_" + Guid.NewGuid().ToString("N"));
        string oldCwd = Directory.GetCurrentDirectory();
        try
        {
            CopyProjectForShadowCompile(ws.ProjectDir, shadowDir, artifactFolder);
            string shadowHcp = Path.Combine(shadowDir, Path.GetFileName(ws.HcpPath));
            var shadowWs = new ProjectWorkspaceContext
            {
                HcpPath = shadowHcp,
                ProjectDir = shadowDir,
                ProjectName = ws.ProjectName,
                SourceHcppPath = null,
                AutoPackHcpp = false
            };
            object compileRes = RunNativeCompileCore(shadowWs);
            var node = JsonSerializer.SerializeToNode(compileRes, Program.WireJson) as JsonObject;
            if (node != null)
            {
                node["hcpPath"] = ws.HcpPath;
                node["hcppPath"] = null;
                if (keepArtifacts) AttachKeptArtifacts(node, ws.ProjectDir, shadowDir, artifactFolder);
                return node;
            }
            return compileRes;
        }
        finally
        {
            try { Directory.SetCurrentDirectory(oldCwd); } catch { }
            try { if (Directory.Exists(shadowDir)) Directory.Delete(shadowDir, recursive: true); } catch { }
        }
    }

    // Copies compiler outputs produced in the shadow directory into <projectDir>\<artifactFolder>\
    // (default B_AI) so nothing is scattered into the project root. Existing files inside that folder
    // are backed up to artifact-backups first; the result carries keptArtifacts + artifactManifest.
    private static void AttachKeptArtifacts(JsonObject node, string projectDir, string shadowDir, string artifactFolder)
    {
        bool compileOk = node["ok"] is JsonValue okValue && okValue.TryGetValue<bool>(out bool okFlag) && okFlag;
        node["keepArtifacts"] = true;
        node["artifactFolder"] = artifactFolder;
        if (!compileOk)
        {
            node["keptArtifacts"] = new JsonArray();
            node["keepArtifactsSkipped"] = "compile_failed: artifacts are only kept when the native compile succeeds.";
            return;
        }

        string artifactDir = Path.Combine(projectDir, artifactFolder);
        var store = new TransactionStore();
        var records = new List<ArtifactWriteRecord>();
        var kept = new JsonArray();
        foreach (string rel in CompileArtifactPolicy.CollectArtifactRelativePaths(shadowDir))
        {
            string source = Path.Combine(shadowDir, rel.Replace('/', Path.DirectorySeparatorChar));
            string target = Path.Combine(artifactDir, rel.Replace('/', Path.DirectorySeparatorChar));
            ArtifactWriteResult write = ArtifactOutputs.WriteBytes(store, target, File.ReadAllBytes(source), overwrite: true);
            if (!write.Ok)
            {
                node["ok"] = false;
                node["code"] = write.Code;
                node["error"] = write.Error;
                node["artifactDir"] = artifactDir;
                node["keptArtifacts"] = kept;
                node["failedArtifact"] = rel;
                node["artifactManifest"] = ArtifactOutputs.BuildManifest(records, allowInsideProject: true);
                return;
            }
            ArtifactWriteRecord rec = write.Record;
            records.Add(rec);
            var item = new JsonObject
            {
                ["relativePath"] = rel,
                ["path"] = rec.Path,
                ["sizeBytes"] = rec.SizeBytes,
                ["sha256"] = rec.Sha256,
                ["overwritten"] = rec.Overwritten
            };
            if (rec.Overwritten)
            {
                item["backupId"] = rec.BackupId;
                item["backupPath"] = rec.BackupPath;
                item["sha256Before"] = rec.Sha256Before;
            }
            kept.Add(item);
        }
        string artifactLogPath = store.WriteCommitLog("artifact", new
        {
            kind = "compile-keep-artifacts",
            tool = "compile_project",
            artifactFolder,
            artifactDir,
            records,
            writtenUtc = DateTime.UtcNow.ToString("o")
        });
        node["artifactDir"] = artifactDir;
        node["keptArtifacts"] = kept;
        node["artifactManifest"] = ArtifactOutputs.BuildManifest(records, allowInsideProject: true);
        node["artifactLogPath"] = artifactLogPath;
    }

    private object RunNativeCompileCore(ProjectWorkspaceContext ws)
    {
        string[] outputs = { "Output.prg", "userprog.prg" };
        foreach (string name in outputs)
            File.Delete(Path.Combine(ws.ProjectDir, name));
        var sw = Stopwatch.StartNew();
        XDocument doc = HcpProjectXml.LoadHcp(ws.HcpPath);
        bool isH530 = HcpProjectXml.IsH530Document(doc);

        if (isH530) RegisterStModelSeries(doc.Root?.Element("GCMModal")?.Value.Trim());
        using var session = OpenProjectSession(ws, doc, isH530);
        Directory.CreateDirectory(Path.Combine(ws.ProjectDir, "Compile"));
        Directory.SetCurrentDirectory(ws.ProjectDir);

        MfcCListHeader fileList = session.FileList;
        _fnUpdateErrFileList((IntPtr)(&fileList));
        _fnClearAllErr();
        ((delegate* unmanaged[Thiscall]<IntPtr, void>)GetVSlot(session.Dmc, 52))(session.Dmc);

        var stPretreatDiags = new List<object>();
        bool compileCompleted = true;
        int stOk = 1;

        if (isH530)
        {
            stOk = RunH530StPretreat(ws, doc, session, &fileList, stPretreatDiags);
            if (stOk != 0)
            {
                IntPtr h530Creater = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr>)GetVSlot(_h530Factory, 1))(_h530Factory);
                H530CompileCfg16 cfg = new()
                {
                    Field0 = 0,
                    Field4 = 8,
                    Field8 = 8,
                    FieldC = 0,
                    PlcCode = (ushort)session.ModuleType
                };
                var fnCreateComp = (delegate* unmanaged[Thiscall]<IntPtr, IntPtr, IntPtr, int, IntPtr, int, int, H530CompileCfg16, IntPtr>)GetVSlot(h530Creater, 0);
                IntPtr h530Comp = fnCreateComp(h530Creater, (IntPtr)(&fileList), _fakeCWnd, 2, session.Dmc, 0, 0, cfg);
                int status = 0;
                DrainMessages();
                ((delegate* unmanaged[Thiscall]<IntPtr, int*, int>)GetVSlot(h530Comp, 0))(h530Comp, &status);
                var (done, _, _) = WaitCompileFinished(120_000);
                compileCompleted = done;
            }
        }
        else
        {
            IntPtr h123Creater = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr>)GetVSlot(_h123Factory, 0))(_h123Factory);
            var fnCreateComp = (delegate* unmanaged[Thiscall]<IntPtr, IntPtr, IntPtr, int, IntPtr, int, int, IntPtr>)GetVSlot(h123Creater, 0);
            IntPtr h123Comp = fnCreateComp(h123Creater, (IntPtr)(&fileList), _fakeCWnd, 2, session.Dmc, 0, 0);
            int steps = 0;
            DrainMessages();
            ((delegate* unmanaged[Thiscall]<IntPtr, int*, int>)GetVSlot(h123Comp, 0))(h123Comp, &steps);
            var (done, _, _) = WaitCompileFinished(90_000);
            compileCompleted = done;
        }

        bool hasError = _fnCheckHaveErr() != 0 || stOk == 0 || !compileCompleted;
        var messages = CollectErrorCenterMessages(out string? summaryLine, out int errorCount, out int warningCount);
        if (stPretreatDiags.Count > 0 && errorCount == 0)
            errorCount = stPretreatDiags.Count;

        // Clean temporary plain .hcp.xml before packing .hcpp
        CleanupTempXmlFiles(ws.ProjectDir);

        var artifacts = Directory.GetFiles(ws.ProjectDir, "*", SearchOption.AllDirectories)
            .Select(f => (Full: f, Rel: Path.GetRelativePath(ws.ProjectDir, f)))
            .Where(x => x.Rel.EndsWith(".prg", StringComparison.OrdinalIgnoreCase) ||
                        x.Rel.StartsWith("Compile" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            .Select(x => new { relativePath = x.Rel, sizeBytes = new FileInfo(x.Full).Length })
            .ToList();

        bool hasPrgArtifact = artifacts.Any(a => outputs.Contains(a.relativePath, StringComparer.OrdinalIgnoreCase) && a.sizeBytes > 0);
        bool ok = !hasError && errorCount == 0 && hasPrgArtifact;

        HcppPackSummary? packed = ok ? ws.CommitIfNeeded() : null;

        return new
        {
            ok,
            hasErrors = !ok,
            errorCount,
            warningCount,
            compileCompleted,
            elapsedMs = sw.ElapsedMilliseconds,
            architecture = isH530 ? "H530" : "H123U",
            gcmModal = doc.Root?.Element("GCMModal")?.Value ?? "",
            summary = summaryLine ?? (ok ? "Compile succeeded (0 errors)." : "Compile failed."),
            diagnostics = messages,
            stPretreatDiagnostics = stPretreatDiags,
            artifacts,
            hcpPath = ws.HcpPath,
            hcppPath = packed?.HcppPath,
            hcppSize = packed?.FileSize
        };
    }

    // =========================================================================
    // 12. DECLARATIVE ONE-SHOT BUILD PROJECT
    // =========================================================================

    private object HandleBuildProject(JsonElement args)
    {
        string projectPath = RequireStr(args, "projectPath");
        string requestedModel = GetStr(args, "model") ?? "H5U";
        string description = GetStr(args, "description") ?? "";
        bool? packOverride = GetNullableBool(args, "packHcpp");
        bool compile = GetBool(args, "compile", defaultValue: true);
        bool confirm = LegacyCompatPolicy.ResolveConfirm(
            "build_project", LegacyCompatPolicy.ParseConfirmArgument(args), LegacyCompatPolicy.IsConfirmCompatEnabled());
        var buildWarnings = new List<string>();

        // Task book §3.4(4): build_project rebuilds its target from scratch (writeMode=buildOutput).
        // An existing target is never overwritten silently: confirm=true is required and a full backup
        // of the existing project is taken before anything is written; replaced files are listed.
        var txStore = new TransactionStore();
        NewProjectTargetProbe buildTarget = NewProjectTargetRules.Probe(projectPath);
        bool preExistingProject = !buildTarget.IsClear;
        BackupManifest? preBuildBackup = null;
        TransactionProjectScope? buildScope = null;
        if (preExistingProject)
        {
            var existingPaths = new JsonArray();
            foreach (string p in buildTarget.ExistingPaths()) existingPaths.Add(p);
            var targetNode = new JsonObject
            {
                ["projectPath"] = buildTarget.InputPath,
                ["targetDir"] = buildTarget.TargetDir,
                ["existingPaths"] = existingPaths
            };
            if (!confirm)
            {
                return new JsonObject
                {
                    ["ok"] = false,
                    ["code"] = TransactionCodes.ConfirmRequired,
                    ["error"] = $"CONFIRM_REQUIRED: build_project (writeMode=buildOutput) rebuilds '{buildTarget.TargetDir}' from scratch and would overwrite the existing project content ({string.Join("; ", buildTarget.ExistingPaths())}). Nothing was written. Pass confirm=true to proceed (a full backup of the existing project is created first; its id/path and the replaced files are returned), or use prepare_edit/apply_edit for an existing project.",
                    ["tool"] = "build_project",
                    ["writeMode"] = "buildOutput",
                    ["requiresConfirm"] = true,
                    ["target"] = targetNode,
                    ["sourceUntouched"] = true
                };
            }
            try
            {
                // Back up exactly the transaction scope of the target: the manifest ProjectDir then equals
                // the scope root restore_backup resolves from the same projectPath (.hcpp: parent dir that
                // holds the archive plus "<stem>_project/"; .hcp/directory: the project dir). A directory
                // target that is not a project yet falls back to a plain directory backup.
                try { buildScope = TransactionScopeRules.Resolve(buildTarget.InputPath); }
                catch (TransactionException)
                {
                    if (buildTarget.Kind == "hcpp")
                    {
                        buildScope = new TransactionProjectScope
                        {
                            InputPath = buildTarget.InputPath,
                            RootDir = Path.GetDirectoryName(buildTarget.InputPath) ?? "",
                            Kind = "hcpp",
                            HcppFileName = Path.GetFileName(buildTarget.InputPath),
                            ScopePrefix = Path.GetFileNameWithoutExtension(buildTarget.InputPath) + "_project/"
                        };
                    }
                }
                string backupAnchor = buildScope?.RootDir ?? buildTarget.TargetDir;
                string backupRoot = txStore.ResolveBackupRoot(GetStr(args, "backupRoot"), backupAnchor);
                if (buildScope != null)
                    preBuildBackup = ProjectBackupStore.CreateScope(backupRoot, buildScope, "pre-build-overwrite", "build_project");
                else if (Directory.Exists(buildTarget.TargetDir))
                    preBuildBackup = ProjectBackupStore.Create(backupRoot, buildTarget.TargetDir, null, "pre-build-overwrite", "build_project");
            }
            catch (TransactionException tex)
            {
                return new JsonObject
                {
                    ["ok"] = false,
                    ["code"] = tex.Code,
                    ["error"] = tex.Message,
                    ["tool"] = "build_project",
                    ["writeMode"] = "buildOutput",
                    ["target"] = targetNode,
                    ["sourceUntouched"] = true
                };
            }
        }

        // A failed rebuild of an existing project must roll back to the pre-build backup instead of
        // leaving a half-built target behind (task book §3.1/§3.5).
        try
        {
        PlcModelDescriptor model = HcpProjectXml.ResolveModel(AutoShopDir, requestedModel);
        // Defer .hcpp packing until the end of the full build + compile pipeline
        ProjectWorkspaceContext ws = HcppContainer.ResolveWorkspace(projectPath, isCreate: true, packHcppOverride: packOverride);
        ProjectWorkspaceContext buildWs = new()
        {
            HcpPath = ws.HcpPath,
            ProjectDir = ws.ProjectDir,
            ProjectName = ws.ProjectName,
            SourceHcppPath = ws.SourceHcppPath,
            AutoPackHcpp = false
        };

        CreateCleanProjectOnDisk(buildWs, model, description, initialMainIl: null);

        // 0A. Optional .flib Libraries
        if (args.TryGetProperty("libraries", out JsonElement libsElem) && libsElem.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement libItem in libsElem.EnumerateArray())
            {
                string? libPath = libItem.ValueKind == JsonValueKind.String ? libItem.GetString() : GetStr(libItem, "flibPath");
                if (string.IsNullOrWhiteSpace(libPath)) continue;
                using var lDoc = JsonDocument.Parse(JsonSerializer.Serialize(new
                {
                    projectPath = buildWs.HcpPath,
                    flibPath = libPath,
                    packHcpp = false
                }, Program.WireJson));
                HandleImportLibrary(lDoc.RootElement);
            }
        }

        // 0B. Hardware (Ethernet IP / Modbus-TCP / COM RTU / Local Expansion Modules)
        if (args.TryGetProperty("hardware", out JsonElement hwElem) && hwElem.ValueKind == JsonValueKind.Object)
        {
            var hwNode = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(hwElem.GetRawText()) ?? new();
            hwNode["projectPath"] = JsonDocument.Parse(JsonSerializer.Serialize(buildWs.HcpPath)).RootElement.Clone();
            hwNode["packHcpp"] = JsonDocument.Parse("false").RootElement.Clone();
            using var hDoc = JsonDocument.Parse(JsonSerializer.Serialize(hwNode, Program.WireJson));
            HandleConfigureHardware(hDoc.RootElement);
        }

        // 0C. Motion Control Axes (Pulse / Virtual / EtherCAT) before POUs so MC_* instructions resolve axis names
        if ((args.TryGetProperty("motionAxes", out JsonElement axesElem) || args.TryGetProperty("axes", out axesElem)) &&
            axesElem.ValueKind == JsonValueKind.Array && axesElem.GetArrayLength() > 0)
        {
            int? cycleUs = GetNullableInt(args, "etherCatCycleUs");
            using var aDoc = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                projectPath = buildWs.HcpPath,
                packHcpp = false,
                etherCatCycleUs = cycleUs,
                axes = axesElem
            }, Program.WireJson));
            HandleConfigureMotionAxes(aDoc.RootElement);
        }

        // 1A. Enums (H530) before Structs & Variables so structs/variables can reference ENUM types
        if (args.TryGetProperty("enums", out JsonElement enumsElem) && enumsElem.ValueKind == JsonValueKind.Array && enumsElem.GetArrayLength() > 0)
        {
            using var eDoc = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                projectPath = buildWs.HcpPath,
                packHcpp = false,
                enums = enumsElem
            }, Program.WireJson));
            HandleUpsertEnums(eDoc.RootElement);
        }

        // 1B. Structs (H530)
        if (args.TryGetProperty("structs", out JsonElement structsElem) && structsElem.ValueKind == JsonValueKind.Array && structsElem.GetArrayLength() > 0)
        {
            using var sDoc = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                projectPath = buildWs.HcpPath,
                packHcpp = false,
                structs = structsElem
            }, Program.WireJson));
            object structResult = HandleUpsertStructs(sDoc.RootElement);
            if (JsonSerializer.SerializeToNode(structResult, Program.WireJson) is JsonObject structObj &&
                structObj["warnings"] is JsonArray structWarnings)
            {
                foreach (JsonNode? item in structWarnings)
                {
                    if (item is JsonValue val && val.TryGetValue<string>(out string? warning) && !string.IsNullOrWhiteSpace(warning))
                        buildWarnings.Add(warning);
                }
            }
        }

        // 2. Functions (.FC) & Function Blocks (.FB) first (both ST & LD) so instances & calls resolve immediately!
        if (args.TryGetProperty("pous", out JsonElement pousElem) && pousElem.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement pou in pousElem.EnumerateArray())
            {
                string kind = (GetStr(pou, "kind") ?? GetStr(pou, "pouKind") ?? "").Trim().ToUpperInvariant();
                string name = GetStr(pou, "name") ?? GetStr(pou, "pouName") ?? "";
                if (kind is "FC" or "FB" ||
                    name.StartsWith("FC_", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("FB_", StringComparison.OrdinalIgnoreCase))
                {
                    UpsertSingleDeclarativePou(buildWs.HcpPath, pou);
                }
            }
        }

        // 3A. Multiple Named Global Variable Tables (optional)
        if (args.TryGetProperty("variableTables", out JsonElement varTablesElem) && varTablesElem.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement vt in varTablesElem.EnumerateArray())
            {
                string tblName = GetStr(vt, "tableName") ?? GetStr(vt, "name") ?? "MainVar";
                if (!vt.TryGetProperty("variables", out JsonElement tVars) || tVars.ValueKind != JsonValueKind.Array)
                    continue;
                using var vtDoc = JsonDocument.Parse(JsonSerializer.Serialize(new
                {
                    projectPath = buildWs.HcpPath,
                    tableName = tblName,
                    packHcpp = false,
                    variables = tVars
                }, Program.WireJson));
                HandleUpsertVariables(vtDoc.RootElement);
            }
        }

        // 3B. Default Global Variables & FB Instances / H3U Symbols
        if (args.TryGetProperty("variables", out JsonElement varsElem) && varsElem.ValueKind == JsonValueKind.Array && varsElem.GetArrayLength() > 0)
        {
            using var vDoc = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                projectPath = buildWs.HcpPath,
                packHcpp = false,
                variables = varsElem
            }, Program.WireJson));
            HandleUpsertVariables(vDoc.RootElement);
        }

        // 4. Non-FB/FC POUs (SBR_* and INT_* first, then MAIN.LD last so CALL SBR_* resolves!)
        if (args.TryGetProperty("pous", out JsonElement pousElem2) && pousElem2.ValueKind == JsonValueKind.Array)
        {
            var nonUdPous = pousElem2.EnumerateArray()
                .Where(p =>
                {
                    string k = (GetStr(p, "kind") ?? GetStr(p, "pouKind") ?? "").Trim().ToUpperInvariant();
                    string n = GetStr(p, "name") ?? GetStr(p, "pouName") ?? "";
                    return k is not ("FB" or "FC") &&
                           !n.StartsWith("FB_", StringComparison.OrdinalIgnoreCase) &&
                           !n.StartsWith("FC_", StringComparison.OrdinalIgnoreCase);
                })
                .OrderBy(p =>
                {
                    string n = (GetStr(p, "name") ?? GetStr(p, "pouName") ?? "").Trim();
                    return n.Equals("MAIN", StringComparison.OrdinalIgnoreCase) || n.Equals("MAIN.LD", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
                })
                .ToList();

            foreach (JsonElement pou in nonUdPous)
            {
                UpsertSingleDeclarativePou(buildWs.HcpPath, pou);
            }
        }

        // 5. Optional HMI tag export
        object? hmiExportSummary = null;
        if (args.TryGetProperty("hmiExport", out JsonElement hmiElem) && hmiElem.ValueKind == JsonValueKind.Object)
        {
            var hmiNode = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(hmiElem.GetRawText()) ?? new();
            hmiNode["projectPath"] = JsonDocument.Parse(JsonSerializer.Serialize(buildWs.HcpPath)).RootElement.Clone();
            using var hmiDoc = JsonDocument.Parse(JsonSerializer.Serialize(hmiNode, Program.WireJson));
            hmiExportSummary = HandleExportHmiTags(hmiDoc.RootElement);
        }

        // 6. Native Compile + Pack .hcpp
        object rawResult;
        bool compileFailed = false;
        if (compile)
        {
            object compResult = RunNativeCompileCore(ws);
            JsonObject compNode = JsonSerializer.SerializeToNode(compResult, Program.WireJson) as JsonObject
                ?? new JsonObject { ["ok"] = true, ["compile"] = JsonSerializer.SerializeToNode(compResult, Program.WireJson) };
            bool compOk = true;
            if (compNode.TryGetPropertyValue("ok", out JsonNode? okNode) &&
                okNode is JsonValue okValue && okValue.TryGetValue<bool>(out bool okFlag))
                compOk = okFlag;
            compileFailed = !compOk;
            rawResult = hmiExportSummary != null
                ? new JsonObject
                {
                    ["compile"] = compNode.DeepClone(),
                    ["hmiExport"] = JsonSerializer.SerializeToNode(hmiExportSummary, Program.WireJson),
                    ["ok"] = compOk
                }
                : compNode;
        }
        else
        {
            CleanupTempXmlFiles(ws.ProjectDir);
            HcppPackSummary? packed = ws.CommitIfNeeded();
            rawResult = new
            {
                ok = true,
                projectName = ws.ProjectName,
                hcpPath = ws.HcpPath,
                hcppPath = packed?.HcppPath,
                hcppSize = packed?.FileSize,
                hmiExport = hmiExportSummary
            };
        }

        // Native compile failure is reported as ok=false in a returned object (not by throwing), so it
        // needs the same rollback as the exception path when an existing target was rebuilt.
        if (compileFailed && preExistingProject && preBuildBackup != null)
        {
            bool rolledBack = TryRollbackBuild(buildScope, buildTarget.TargetDir, preBuildBackup, out string? rbError);
            string rollbackCode = rolledBack ? TransactionCodes.ApplyFailedRolledBack : TransactionCodes.ApplyFailedRollbackFailed;
            string rollbackMessage = rolledBack
                ? $"{rollbackCode}: native compile failed; the existing target was restored from pre-build backup '{preBuildBackup.BackupId}'."
                : $"{rollbackCode}: native compile failed and automatic rollback also failed ({rbError}). Restore backup '{preBuildBackup.BackupId}' at '{preBuildBackup.BackupPath}' manually.";
            var failure = new JsonObject
            {
                ["ok"] = false,
                ["code"] = rollbackCode,
                ["error"] = rollbackMessage,
                ["tool"] = "build_project",
                ["writeMode"] = "buildOutput",
                ["target"] = new JsonObject
                {
                    ["projectPath"] = buildTarget.InputPath,
                    ["targetDir"] = buildTarget.TargetDir
                },
                ["backupId"] = preBuildBackup.BackupId,
                ["backupPath"] = preBuildBackup.BackupPath,
                ["rolledBack"] = rolledBack,
                ["rollbackAvailable"] = true,
                ["preExistingProject"] = true
            };
            if (buildWarnings.Count > 0)
                failure["warnings"] = TxStrArray(buildWarnings);
            if (rawResult is JsonObject rawObj)
            {
                if (rawObj.TryGetPropertyValue("compile", out JsonNode? compileNode) && compileNode != null)
                    failure["compile"] = compileNode.DeepClone();
                else
                    failure["compile"] = rawObj.DeepClone();
                if (rawObj.TryGetPropertyValue("hmiExport", out JsonNode? hmiNode) && hmiNode != null)
                    failure["hmiExport"] = hmiNode.DeepClone();
            }
            return failure;
        }
        JsonObject buildResult = AttachBuildOutputDeclaration(rawResult, ws, buildTarget, preExistingProject, preBuildBackup);
        buildResult["warnings"] = TxStrArray(buildWarnings);
        return buildResult;
        }
        catch (Exception ex) when (preExistingProject && preBuildBackup != null)
        {
            bool rolledBack = TryRollbackBuild(buildScope, buildTarget.TargetDir, preBuildBackup, out string? rbError);
            string rollbackCode = rolledBack ? TransactionCodes.ApplyFailedRolledBack : TransactionCodes.ApplyFailedRollbackFailed;
            string message = rolledBack
                ? $"{rollbackCode}: build_project failed; the existing target was restored from pre-build backup '{preBuildBackup.BackupId}'. Build error: {ex.Message}"
                : $"{rollbackCode}: build_project failed and automatic rollback also failed ({rbError}). Restore backup '{preBuildBackup.BackupId}' at '{preBuildBackup.BackupPath}' manually. Build error: {ex.Message}";
            var failure = new JsonObject
            {
                ["ok"] = false,
                ["code"] = rollbackCode,
                ["error"] = message,
                ["tool"] = "build_project",
                ["writeMode"] = "buildOutput",
                ["target"] = new JsonObject
                {
                    ["projectPath"] = buildTarget.InputPath,
                    ["targetDir"] = buildTarget.TargetDir
                },
                ["backupId"] = preBuildBackup.BackupId,
                ["backupPath"] = preBuildBackup.BackupPath,
                ["rolledBack"] = rolledBack,
                ["rollbackAvailable"] = true
            };
            // Keep the original failure code visible: the rollback wrapper above replaces the top-level
            // code with APPLY_FAILED_ROLLED_BACK, which would otherwise hide specific errors such as
            // ST_SERIES_NOT_SUPPORTED / ST_MODEL_NOT_FOUND raised by the build or compile phase.
            if (ex is ToolErrorException toolErr) failure["underlyingCode"] = toolErr.Code;
            failure["underlyingError"] = ex.Message;
            if (buildWarnings.Count > 0)
                failure["warnings"] = TxStrArray(buildWarnings);
            return failure;
        }
    }

    // Restores an existing build target from its pre-build backup after a failed rebuild and verifies
    // the restored scope against the backup fingerprint. Returns false when restore or verification fails.
    private static bool TryRollbackBuild(TransactionProjectScope? scope, string targetDir, BackupManifest backup, out string? error)
    {
        error = null;
        try
        {
            string root = scope?.RootDir ?? targetDir;
            DirectorySnapshot before = scope != null
                ? TransactionRules.CaptureScope(scope, root)
                : ProjectSnapshotRules.CaptureDirectory(root);
            ProjectBackupStore.RestoreInto(backup.BackupPath, backup, root, before);
            DirectorySnapshot after = scope != null
                ? TransactionRules.CaptureScope(scope, root)
                : ProjectSnapshotRules.CaptureDirectory(root);
            if (!string.Equals(after.Fingerprint, backup.ProjectFingerprint, StringComparison.OrdinalIgnoreCase))
            {
                error = $"fingerprint mismatch after restore (current {after.Fingerprint[..16]}..., backup {backup.ProjectFingerprint[..16]}...)";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    // Declares build_project output explicitly (writeMode=buildOutput): target directory scope, plus
    // the pre-build backup and the list of replaced/created/removed files when an existing project
    // was rebuilt with confirm=true.
    private static JsonObject AttachBuildOutputDeclaration(object rawResult, ProjectWorkspaceContext ws, NewProjectTargetProbe target, bool preExistingProject, BackupManifest? preBuildBackup)
    {
        JsonObject node = rawResult as JsonObject
            ?? JsonSerializer.SerializeToNode(rawResult, Program.WireJson) as JsonObject
            ?? new JsonObject { ["ok"] = true, ["result"] = JsonSerializer.SerializeToNode(rawResult, Program.WireJson) };
        node["writeMode"] = "buildOutput";
        node["allowedInsideProject"] = true;
        node["preExistingProject"] = preExistingProject;
        node["declaredScope"] = new JsonObject
        {
            ["kind"] = "buildOutput",
            ["targetDir"] = ws.ProjectDir,
            ["hcpPath"] = ws.HcpPath,
            ["hcppPath"] = target.Kind == "hcpp" ? target.HcppPath : null,
            ["allowedGlobs"] = TxStrArray(new[] { ws.ProjectDir.Replace('\\', '/').TrimEnd('/') + "/**" })
        };
        node["backupId"] = preBuildBackup?.BackupId;
        node["backupPath"] = preBuildBackup?.BackupPath;
        node["rollbackAvailable"] = preBuildBackup != null;
        if (preBuildBackup != null)
        {
            // For a .hcpp scope the backup also holds the archive file at the scope root; the rebuilt
            // directory is the "<stem>_project/" subtree of the manifest.
            string? hcppPrefix = target.Kind == "hcpp" && !string.IsNullOrEmpty(target.HcppPath)
                ? Path.GetFileNameWithoutExtension(target.HcppPath) + "_project/"
                : null;
            BuildOverwriteDiff diff = Directory.Exists(ws.ProjectDir)
                ? BuildOverwriteRules.CompareWithManifest(preBuildBackup, ws.ProjectDir, hcppPrefix)
                : new BuildOverwriteDiff();
            var overwritten = new JsonObject
            {
                ["backupId"] = preBuildBackup.BackupId,
                ["backupPath"] = preBuildBackup.BackupPath,
                ["filesCreated"] = TxStrArray(diff.Created),
                ["filesModified"] = TxStrArray(diff.Modified),
                ["filesRemoved"] = TxStrArray(diff.Removed),
                ["createdCount"] = diff.Created.Count,
                ["modifiedCount"] = diff.Modified.Count,
                ["removedCount"] = diff.Removed.Count,
                ["changedFileCount"] = diff.Created.Count + diff.Modified.Count + diff.Removed.Count
            };
            if (target.Kind == "hcpp" && !string.IsNullOrEmpty(target.HcppPath))
            {
                string archiveRel = Path.GetFileName(target.HcppPath);
                BackupFileInfo? before = preBuildBackup.Files.FirstOrDefault(f =>
                    string.Equals(f.RelativePath.Replace('\\', '/'), archiveRel, StringComparison.OrdinalIgnoreCase));
                string? afterSha = File.Exists(target.HcppPath) ? ProjectSnapshotRules.ComputeSha256(target.HcppPath) : null;
                overwritten["hcppArchive"] = new JsonObject
                {
                    ["path"] = target.HcppPath,
                    ["beforeSha256"] = before?.Sha256,
                    ["afterSha256"] = afterSha,
                    ["change"] = before == null
                        ? (afterSha == null ? "absent" : "created")
                        : (afterSha == null ? "removed" : (string.Equals(before.Sha256, afterSha, StringComparison.OrdinalIgnoreCase) ? "unchanged" : "modified"))
                };
            }
            node["overwrittenExistingProject"] = overwritten;
        }
        return node;
    }

    private void UpsertSingleDeclarativePou(string hcpPath, JsonElement pou)
    {
        string name = GetStr(pou, "name") ?? GetStr(pou, "pouName") ?? throw new ArgumentException("Each POU in 'pous' requires 'name'.");
        string stem = Path.GetFileNameWithoutExtension(name);
        string kind = (GetStr(pou, "kind") ?? GetStr(pou, "pouKind") ?? (
            stem.Equals("MAIN", StringComparison.OrdinalIgnoreCase) ? "MAIN" :
            stem.StartsWith("FB_", StringComparison.OrdinalIgnoreCase) ? "FB" :
            stem.StartsWith("FC_", StringComparison.OrdinalIgnoreCase) ? "FC" :
            stem.StartsWith("INT_", StringComparison.OrdinalIgnoreCase) ? "INT" : "SBR"
        )).Trim().ToUpperInvariant();

        bool hasCode = pou.TryGetProperty("code", out var cProp) && cProp.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(cProp.GetString());
        bool hasLd = pou.TryGetProperty("networks", out _) || (pou.TryGetProperty("il", out var ilP) && ilP.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(ilP.GetString()));
        string lang = (GetStr(pou, "language") ?? (hasLd && !hasCode ? "LD" : (kind is "FB" or "FC" ? "ST" : "LD"))).Trim().ToUpperInvariant();

        JsonElement? parameters = pou.TryGetProperty("parameters", out var pArr) ? pArr : (pou.TryGetProperty("variables", out var vArr) ? vArr : null);
        string? interruptEvent = GetStr(pou, "interruptEvent");
        int? eventId = GetNullableInt(pou, "eventId");
        int? timerMs = GetNullableInt(pou, "timerMs");

        if (lang == "ST")
        {
            string code = RequireStr(pou, "code");
            using var stDoc = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                projectPath = hcpPath,
                pouName = name,
                pouKind = kind,
                code,
                parameters,
                replaceParameters = GetBool(pou, "replaceParameters", false),
                interruptEvent,
                eventId,
                timerMs,
                packHcpp = false
            }, Program.WireJson));
            HandleUpsertStPou(stDoc.RootElement);
        }
        else
        {
            string il = ExtractCombinedIlFromArgs(pou);
            using var ldDoc = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                projectPath = hcpPath,
                pouName = name,
                pouKind = kind,
                il,
                parameters,
                replaceParameters = GetBool(pou, "replaceParameters", false),
                interruptEvent,
                eventId,
                timerMs,
                packHcpp = false
            }, Program.WireJson));
            HandleWriteLadderIl(ldDoc.RootElement);
        }
    }

    // =========================================================================
    // INTERNAL NATIVE SESSION & HELPERS
    // =========================================================================

    private sealed class NativeProjectSession : IDisposable
    {
        public required AutoshopEngine Owner { get; init; }
        public required bool IsH530 { get; init; }
        public required int ModuleType { get; init; }
        public required string TempPlainXmlPath { get; init; }
        public required MfcCListHeader FileList { get; init; }
        public required IntPtr HwQueryer { get; init; }
        public required IntPtr InsQueryer { get; init; }
        public required IntPtr Dmc { get; init; }
        public required IntPtr Converter { get; init; }

        public void Dispose()
        {
            if (IsH530 && Owner._fnReleaseSysRes != null)
                Owner._fnReleaseSysRes();
            try
            {
                if (!string.IsNullOrEmpty(TempPlainXmlPath) && File.Exists(TempPlainXmlPath))
                    File.Delete(TempPlainXmlPath);
            }
            catch { }
        }
    }

    private NativeProjectSession OpenProjectSession(ProjectWorkspaceContext ws, XDocument doc, bool isH530)
    {
        SetArchitectureFlag(isH530);
        string enc = doc.Root?.Element("ProjEncodingFormat")?.Value?.Trim() ?? "GB2312";
        string authCode = doc.Root?.Element("AuthorityCode")?.Value?.Trim() ?? "";
        SetProjectEncodingAndAuth(enc, authCode);

        string hwDll = doc.Root?.Element("HardwareFile")?.Value?.Trim() ?? (isH530 ? "H5U.dll" : "H3U.dll");
        string hwDllFullPath = Path.Combine(AutoShopDir, "device", hwDll);
        string modalName = doc.Root?.Element("GCMModal")?.Value?.Trim() ?? Path.GetFileNameWithoutExtension(hwDll);
        uint varAllocVer = uint.TryParse(doc.Root?.Element("VarAllocVersion")?.Value, out uint vav) ? vav : (isH530 ? 1u : 0u);

        var (hwQ, insQ, modType) = InitHardwareAndInstructionQueryers(hwDllFullPath);

        string plainXmlPath = HcpProjectXml.WritePlainTempXmlForQueryer(doc, ws.HcpPath, filterUnboundH123Interrupts: !isH530);
        MfcCListHeader fileList = LoadNativeFileListFromPlainXml(plainXmlPath);

        Directory.SetCurrentDirectory(ws.ProjectDir);

        if (isH530)
        {
            // Synchronize configured Motion Axes into HeadlessAxisMgrCallBack before initializing H530 system resources
            ActiveProjectAxes = HardwareAndMotionConfig.ReadAxesFromProject(ws.ProjectDir);

            _fnReleaseSysRes();
            if (_fnSetGcmModal != null)
                _fnSetGcmModal(MakeByValCStringW(modalName));

            // Address ranges must be set before InitSysRes; otherwise native init may treat stored
            // addresses outside the default range as invalid and reallocate them (e.g. H6UA16).
            ApplyGcmAddrRange(hwQ);

            _fnInitSysRes(
                (IntPtr)(&fileList),
                MakeByValCStringW(hwDllFullPath),
                MakeByValCStringW(Path.Combine(AutoShopDir, "xml", "SysDataTypeDef.xml")),
                MakeByValCStringW(Path.Combine(AutoShopDir, "xml", "SysVarDef.xml")),
                MakeByValCStringW(ws.ProjectDir),
                varAllocVer,
                MakeByValCStringW(modalName),
                1,
                // Last flag = 0 preserves variable addresses saved in the .gvt tables; passing 1 makes
                // InitSysRes reallocate every variable from scratch. Unallocated variables (FFFFFFFF)
                // are still assigned by the explicit AllocUDVarAddr call below.
                0);

            SyncH530Libraries(ws.ProjectDir);
            ApplyGcmAddrRange(hwQ);

            var allVarTables = GetAllH530VarTableNames(doc);
            if (_fnClearVarTblOrder != null) _fnClearVarTblOrder();
            if (_fnAddVarTblName != null)
            {
                foreach (string tbl in allVarTables)
                    _fnAddVarTblName(MakeByValCStringW(tbl));
            }
            foreach (string tbl in allVarTables)
                _fnLoadVarTbl(MakeByValCStringW(tbl));

            RegisterProjectEcamVariables(doc);

            // Register AutoShop's built-in EtherCAT slave status variables (_sETCSLV_INFO, type code 64).
            // ST code may reference either the axis-side name (tag 0x80000107) or the EtherCAT slave
            // device name (tag 0x20000122) — register both, deduplicated.
            if (_fnCreateEtherCATVar != null)
            {
                if (_fnClearEtherCATVarTable != null) _fnClearEtherCATVarTable();
                var ecatVarNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var ax in ActiveProjectAxes)
                {
                    if (!string.IsNullOrWhiteSpace(ax.SlaveModelName))
                        ecatVarNames.Add(ax.SlaveModelName);
                }
                foreach (string slaveName in HardwareAndMotionConfig.ReadEtherCatSlaveNames(ws.ProjectDir))
                    ecatVarNames.Add(slaveName);
                foreach (string ecatVarName in ecatVarNames)
                {
                    IntPtr pEcatVar = _fnCreateEtherCATVar(MakeByValCStringW(ecatVarName), 64, MakeByValCStringW("_sETCSLV_INFO"));
                }
            }

            if (_fnUpdateVarAliasElem != null) _fnUpdateVarAliasElem();
            long prjZero = 0;
            int allocErr = 0;
            if (_fnAllocUdVarAddr3 != null) _fnAllocUdVarAddr3(0, &prjZero, &allocErr);
        }

        IntPtr dmc = CreateDataManageCenter(ws.HcpPath, hwDllFullPath);
        string gdt = FindExistingOrDefault(ws.ProjectDir, "VarList.gdt");
        string crs = FindExistingOrEmpty(ws.ProjectDir, "CrossTable.crs");
        string sdt = FindExistingOrDefault(ws.ProjectDir, "Config.sdt");
        string dev = FindExistingOrDefault(ws.ProjectDir, "DeviceTable.dev");
        string gdtx = isH530 ? FindExistingOrDefault(ws.ProjectDir, "ElemBitComm.gdtx") : "";

        fixed (char* pGdt = gdt, pCrs = crs, pSdt = sdt, pDev = dev, pGdtx = gdtx)
        {
            var fnLoadBase = (delegate* unmanaged[Thiscall]<IntPtr, char*, char*, char*, char*, char*, int, int>)GetVSlot(dmc, 15);
            fnLoadBase(dmc, pGdt, pCrs, pSdt, pDev, pGdtx, isH530 ? 1 : 0);
        }
        ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, IntPtr, IntPtr, void>)GetVSlot(dmc, 5))(dmc, hwQ, insQ, IntPtr.Zero);

        IntPtr cvt;
        MfcCListHeader emptyList = new() { nBlockSize = 10 };
        if (isH530)
        {
            IntPtr h530Creater = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr>)GetVSlot(_h530Factory, 1))(_h530Factory);
            cvt = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, IntPtr, int, IntPtr, IntPtr>)GetVSlot(h530Creater, 1))(
                h530Creater, (IntPtr)(&emptyList), _fakeCWnd, 1, dmc);
        }
        else
        {
            IntPtr h123Creater = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr>)GetVSlot(_h123Factory, 0))(_h123Factory);
            cvt = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, IntPtr, int, IntPtr, IntPtr>)GetVSlot(h123Creater, 1))(
                h123Creater, (IntPtr)(&emptyList), _fakeCWnd, 1, dmc);
        }

        return new NativeProjectSession
        {
            Owner = this,
            IsH530 = isH530,
            ModuleType = modType,
            TempPlainXmlPath = plainXmlPath,
            FileList = fileList,
            HwQueryer = hwQ,
            InsQueryer = insQ,
            Dmc = dmc,
            Converter = cvt
        };
    }

    private string ConvertIlAndSaveLd(ProjectWorkspaceContext ws, XDocument doc, bool isH530, string fullLdPath, string ilText)
    {
        using var session = OpenProjectSession(ws, doc, isH530);
        MfcCListHeader fl = session.FileList;
        _fnUpdateErrFileList((IntPtr)(&fl));

        Dictionary<string, string> preservedStbCodes = CaptureExistingStbCodes(session, fullLdPath);

        IntPtr pIl = CreateILData();
        IntPtr pLd = CreateLDData();
        TextDataSetText(pIl, NormalizeIlForArchitecture(ilText, isH530));
        _fnSetCheckVar(isH530 ? 1 : 0);
        _fnClearAllErr();

        var fnConvIlToLd = (delegate* unmanaged[Thiscall]<IntPtr, IntPtr, IntPtr, int, int, int>)GetVSlot(session.Converter, 16);
        int i2lOk = fnConvIlToLd(session.Converter, pIl, pLd, 0, 0);
        if (i2lOk == 0)
        {
            var diags = CollectErrorCenterMessages(out _, out _, out _);
            string detail = diags.Count > 0
                ? string.Join("; ", diags.Select(d => d.Message))
                : "Check operand names, variable declarations, and branch balance (MPS/MRD/MPP, ORB, ANB).";
            throw new InvalidOperationException($"Ladder IL -> LD conversion failed for '{Path.GetFileName(fullLdPath)}': {detail}");
        }

        ConvertLdBlocksToInlineInstructions(pLd);
        RestorePreservedStbCodes(pLd, preservedStbCodes, fullLdPath);

        if (!BaseDataSave(pLd, fullLdPath))
            throw new InvalidOperationException($"Failed to save native Ladder file '{fullLdPath}'.");

        return DecompileLdToIl(session, fullLdPath);
    }

    private const int StbCodeFieldOffset = 0x1D0;

    private Dictionary<string, string> CaptureExistingStbCodes(NativeProjectSession session, string fullLdPath, bool requireReadableExisting = true)
    {
        var preserved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(fullLdPath)) return preserved;

        string oldIl = DecompileLdToIl(session, fullLdPath);
        if (string.IsNullOrEmpty(oldIl))
        {
            if (requireReadableExisting)
                throw new InvalidOperationException($"Failed to read existing ladder file '{fullLdPath}' before rewriting; save aborted to avoid losing ST execution blocks.");
            return preserved;
        }

        List<string> captions = Regex.Matches(oldIl, @"\bEXECUTE\s+(_STB[A-Za-z0-9_]+)\b", RegexOptions.IgnoreCase)
            .Cast<Match>()
            .Select(m => m.Groups[1].Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (captions.Count == 0) return preserved;

        IntPtr pOldLd = CreateLDData();
        if (!BaseDataOpen(pOldLd, fullLdPath))
            throw new InvalidOperationException($"Failed to open existing ladder file '{fullLdPath}' before rewriting; save aborted to avoid losing ST execution blocks.");

        var fnFindStb = (delegate* unmanaged[Thiscall]<IntPtr, IntPtr, IntPtr>)GetVSlot(pOldLd, 92);
        foreach (string caption in captions)
        {
            IntPtr pStb = fnFindStb(pOldLd, MakeByValCStringW(caption));
            if (pStb == IntPtr.Zero)
                throw new InvalidOperationException($"Existing ST execution block '{caption}' referenced by '{Path.GetFileName(fullLdPath)}' was not found; save aborted.");
            string code = CallCStringGetter(pStb, 71);
            if (!string.IsNullOrEmpty(code))
                preserved[caption] = code;
        }
        return preserved;
    }

    private void RestorePreservedStbCodes(IntPtr pLd, Dictionary<string, string> preserved, string fullLdPath)
    {
        if (preserved.Count == 0) return;
        var fnFindStb = (delegate* unmanaged[Thiscall]<IntPtr, IntPtr, IntPtr>)GetVSlot(pLd, 92);
        foreach (var item in preserved)
        {
            IntPtr pStb = fnFindStb(pLd, MakeByValCStringW(item.Key));
            if (pStb == IntPtr.Zero)
                throw new InvalidOperationException($"Cannot preserve ST execution block '{item.Key}' in '{Path.GetFileName(fullLdPath)}': corresponding EXECUTE block was not found after IL->LD conversion; save aborted.");
            AssignCStringW((IntPtr)(pStb + StbCodeFieldOffset), item.Value);
            string verify = CallCStringGetter(pStb, 71);
            if (!string.Equals(verify, item.Value, StringComparison.Ordinal))
                throw new InvalidOperationException($"Failed to restore ST execution block '{item.Key}' in '{Path.GetFileName(fullLdPath)}'; save aborted.");
        }
    }

    // Convert CLDBlock (2D block, type 14) objects produced by ConvIlToLd into native 1D elements:
    //  - regular application-instruction blocks -> CLDInst (type 5)
    //  - comparator contacts (LD=/AND=/OR=/...) -> native comparator-contact element (CreateLDElement type 10)
    // Comparator contacts share the CLDBlock class but have a distinct vtable as contacts; converting
    // them to CLDInst breaks the ladder, so they use the type-10 template instead.
    // No RVA constant is used here: CList iteration is resolved from InterfaceMgr's decorated exports
    // (GetProcAddress) and the reference vtables come from AutoShop's own element factory templates.
    private void ConvertLdBlocksToInlineInstructions(IntPtr pLd)
    {
        const int CompareContactElementKind = LadderCompareContactElementType;

        IntPtr fnHeadPosPtr = GetProcAddress(_hIm, ClistHeadPosExportName);
        IntPtr fnNextPtr = GetProcAddress(_hIm, ClistNextExportName);
        if (fnHeadPosPtr == IntPtr.Zero || fnNextPtr == IntPtr.Zero)
            throw new ToolErrorException("E_NATIVE_IAT_MISMATCH",
                "InterfaceMgr.dll 未导出 CList<SmartPtr<CLDElement>>::GetHeadPosition / GetNext，IL->LD 转换后的一维内联转换不可用，已中止且未写入任何文件。");
        var fnGetHeadPos = (delegate* unmanaged[Thiscall]<IntPtr, IntPtr>)fnHeadPosPtr;
        var fnGetNext = (delegate* unmanaged[Thiscall]<IntPtr, IntPtr*, IntPtr>)fnNextPtr;

        // Reference vtables: factory templates for 1D instruction (kind 5, mode 0), 2D block
        // (kind 5, mode 1) and comparator contact (kind 10, mode 0).
        var fnCreateLdElement = (delegate* unmanaged[Thiscall]<IntPtr, int, int, IntPtr>)GetVSlot(pLd, 10);
        IntPtr instRef = fnCreateLdElement(pLd, LadderInstElementType, 0);
        IntPtr blockRef = fnCreateLdElement(pLd, LadderInstElementType, 1);
        IntPtr cmpRef = fnCreateLdElement(pLd, CompareContactElementKind, 0);
        if (instRef == IntPtr.Zero || blockRef == IntPtr.Zero || cmpRef == IntPtr.Zero)
            throw new ToolErrorException("E_NATIVE_TEMPLATE_MISMATCH",
                $"元素工厂未能提供 1D 指令/2D 块/比较触点模板（1d={instRef != IntPtr.Zero}, 2d={blockRef != IntPtr.Zero}, cmp={cmpRef != IntPtr.Zero}），IL->LD 转换后的一维内联转换不可用，已中止且未写入任何文件。");
        IntPtr vtInst = Marshal.ReadIntPtr(instRef);
        IntPtr vtBlock = Marshal.ReadIntPtr(blockRef);
        IntPtr vtCmp = Marshal.ReadIntPtr(cmpRef);
        if (vtInst == IntPtr.Zero || vtBlock == IntPtr.Zero || vtCmp == IntPtr.Zero
            || vtInst == vtBlock || vtInst == vtCmp || vtCmp == vtBlock)
            throw new ToolErrorException("E_NATIVE_TEMPLATE_MISMATCH",
                $"元素模板 vtable 未通过自检（vt1d=0x{vtInst.ToInt64():X}, vt2d=0x{vtBlock.ToInt64():X}, vtCmp=0x{vtCmp.ToInt64():X}），IL->LD 转换后的一维内联转换不可用，已中止且未写入任何文件。");

        var blocks = new List<IntPtr>();
        var compareBlocks = new List<IntPtr>();
        IntPtr connList = pLd + LadderConnListOffset;
        IntPtr connPos = fnGetHeadPos(connList);
        int connGuard = 0;
        while (connPos != IntPtr.Zero && connGuard++ < 500)
        {
            IntPtr connSlot = fnGetNext(connList, &connPos);
            if (connSlot == IntPtr.Zero) break;
            IntPtr connHandle = Marshal.ReadIntPtr(connSlot);
            IntPtr conn = connHandle == IntPtr.Zero ? IntPtr.Zero : Marshal.ReadIntPtr(connHandle, 4);
            if (conn == IntPtr.Zero) continue;

            IntPtr elemList = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr>)GetVSlot(conn, 5))(conn);
            if (elemList == IntPtr.Zero) continue;
            IntPtr elemPos = fnGetHeadPos(elemList);
            int elemGuard = 0;
            while (elemPos != IntPtr.Zero && elemGuard++ < 200)
            {
                IntPtr elemSlot = fnGetNext(elemList, &elemPos);
                if (elemSlot == IntPtr.Zero) break;
                IntPtr elemHandle = Marshal.ReadIntPtr(elemSlot);
                IntPtr elem = elemHandle == IntPtr.Zero ? IntPtr.Zero : Marshal.ReadIntPtr(elemHandle, 4);
                if (elem == IntPtr.Zero) continue;

                if (Marshal.ReadIntPtr(elem) != vtBlock) continue;
                if (Marshal.ReadInt32(elem, LadderElementTypeOffset) == CompareContactElementKind)
                    compareBlocks.Add(elem);
                else if (IsInlineConvertibleInstructionBlock(elem))
                    blocks.Add(elem);
            }
        }
        if (blocks.Count == 0 && compareBlocks.Count == 0) return;

        // +0x04 is the per-POU element ordinal/ID; forcing a constant value makes elements collide
        // when a POU has multiple networks and corrupts the saved connector/network order.
        int[] preservedOffsets = { 0x04, 0x1C, 0x2C, 0x30, 0x34, 0x38, 0x3C, 0x44, LadderTextOffset };

        if (blocks.Count > 0)
        {
            byte[] templateBytes = new byte[LadderElementSize];
            Marshal.Copy(instRef, templateBytes, 0, LadderElementSize);
            foreach (IntPtr block in blocks)
            {
                byte[] blockBytes = new byte[LadderElementSize];
                Marshal.Copy(block, blockBytes, 0, LadderElementSize);
                Marshal.Copy(templateBytes, 0, block, LadderElementSize);
                foreach (int off in preservedOffsets)
                    Marshal.WriteInt32(block, off, BitConverter.ToInt32(blockBytes, off));
                // Preserve source topology/scalar flags as well: in multi-contact rungs these
                // can be 6/0 (not always 1/1); forcing constants breaks following elements.
                Marshal.WriteInt32(block, 0x08, BitConverter.ToInt32(blockBytes, 0x08));
                Marshal.WriteInt32(block, 0x28, BitConverter.ToInt32(blockBytes, 0x28));
            }
        }

        if (compareBlocks.Count > 0)
        {
            byte[] templateBytes = new byte[LadderElementSize];
            Marshal.Copy(cmpRef, templateBytes, 0, LadderElementSize);
            foreach (IntPtr block in compareBlocks)
            {
                byte[] blockBytes = new byte[LadderElementSize];
                Marshal.Copy(block, blockBytes, 0, LadderElementSize);
                Marshal.Copy(templateBytes, 0, block, LadderElementSize);
                // Comparator contacts use their source scalar state: +0x08 distinguishes leading
                // LD= contact (0) from serial AND= contact (1); forcing 0 breaks AND=/OR= networks.
                // Preserve +0x28 too: in branched rungs (MPS/MRD/MPP) it encodes topology flags;
                // dropping it makes ConvLdToIl fail on networks such as AND= comparisons.
                Marshal.WriteInt32(block, 0x08, BitConverter.ToInt32(blockBytes, 0x08));
                Marshal.WriteInt32(block, 0x28, BitConverter.ToInt32(blockBytes, 0x28));
                foreach (int off in preservedOffsets)
                    Marshal.WriteInt32(block, off, BitConverter.ToInt32(blockBytes, off));
            }
        }
    }

    private static bool IsInlineConvertibleInstructionBlock(IntPtr elem)
    {
        // Comparator contacts are handled separately; exclude them from CLDInst conversion.
        if (Marshal.ReadInt32(elem, 0x20) == 10) return false;

        int textPtr = Marshal.ReadInt32(elem, 0x4C);
        if (textPtr == 0) return false;
        string text = (Marshal.PtrToStringUni((IntPtr)textPtr) ?? "").Trim();
        if (text.Length == 0) return false;

        int n = 0;
        while (n < text.Length && (char.IsLetterOrDigit(text[n]) || text[n] == '_')) n++;
        if (n == 0) return false;
        string mnemonic = text.Substring(0, n).ToUpperInvariant();
        switch (mnemonic)
        {
            case "LD":
            case "LDI":
            case "LDP":
            case "LDF":
            case "AND":
            case "ANI":
            case "ANDP":
            case "ANDF":
            case "OR":
            case "ORI":
            case "ORP":
            case "ORF":
            case "OUT":
            case "MEP":
            case "MEF":
                return false;
        }
        // Any operator immediately glued to the mnemonic (LD=, AND<>, OR>=, ...) is a comparator contact.
        if (n < text.Length && "=<>!".IndexOf(text[n]) >= 0) return false;
        return true;
    }

    private string DecompileLdToIl(NativeProjectSession session, string fullLdPath)
    {
        IntPtr pLd = CreateLDData();
        IntPtr pIl = CreateILData();
        if (!BaseDataOpen(pLd, fullLdPath))
            return "";
        var fnConvLdToIl = (delegate* unmanaged[Thiscall]<IntPtr, IntPtr, IntPtr, int>)GetVSlot(session.Converter, 17);
        int ok = fnConvLdToIl(session.Converter, pLd, pIl);
        return ok != 0 ? TextDataGetText(pIl) : "";
    }

    private string ReadStFileText(string fullStPath)
    {
        IntPtr pSt = CreateSTData();
        if (!BaseDataOpen(pSt, fullStPath))
            return "";
        return FnTextBaseGetText != null ? ReadCStringW(FnTextBaseGetText(pSt)) : TextDataGetText(pSt);
    }

    private int RunH530StPretreat(
        ProjectWorkspaceContext ws,
        XDocument doc,
        NativeProjectSession session,
        MfcCListHeader* pFileList,
        List<object> stDiagnosticsOut)
    {
        string stTempDir = Path.Combine(ws.ProjectDir, "STTemp");
        if (Directory.Exists(stTempDir))
            Directory.Delete(stTempDir, recursive: true);

        string compDir = Path.Combine(ws.ProjectDir, "Compile");
        if (Directory.Exists(compDir))
        {
            foreach (string rf in Directory.GetFiles(compDir, "*.rst"))
                File.Delete(rf);
        }

        ActiveH530FileList = pFileList;
        ActiveH530Dir = ws.ProjectDir;

        IntPtr cst = _fnGetStCompiler();
        ((delegate* unmanaged[Thiscall]<IntPtr, void>)GetVSlot(cst, 37))(cst); // Reset CSTCompiler internal AST cache
        ((delegate* unmanaged[Thiscall]<IntPtr, void>)GetVSlot(cst, 45))(cst); // Force full rebuild ([cst+0x62c] = 1)

        IntPtr pStCb = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, int>)&HeadlessStEditorQuery;
        ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, IntPtr, void>)GetVSlot(cst, 33))(cst, pStCb, pStCb);

        string h530Enc = doc.Root?.Element("ProjEncodingFormat")?.Value?.Trim() ?? "GB2312";
        int encCode = string.Equals(h530Enc, "UTF-8", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        int md5Ver = _fnGetProjMd5Ver != null && _fnGetProjMd5Ver() > 0 ? (int)_fnGetProjMd5Ver() : 8;

        var tagById = new Dictionary<int, IntPtr>();
        var stbNodes = new List<IntPtr>();
        IntPtr firstTag = IntPtr.Zero;
        for (IntPtr node = pFileList->pNodeHead; node != IntPtr.Zero; node = *(IntPtr*)node)
        {
            IntPtr pTag = node + 8;
            if (firstTag == IntPtr.Zero) firstTag = pTag;
            int id = *(int*)(pTag + 0x00);
            int ft = *(int*)(pTag + 0x04);
            tagById[id] = pTag;
            if (ft == 84) stbNodes.Add(node);
        }

        if (firstTag != IntPtr.Zero)
            ((delegate* unmanaged[Thiscall]<IntPtr, int, IntPtr, void>)GetVSlot(cst, 41))(cst, 0, firstTag);

        ((delegate* unmanaged[Thiscall]<IntPtr, void>)GetVSlot(cst, 1))(cst);

        foreach (IntPtr stbNode in stbNodes)
        {
            IntPtr pStbTag = stbNode + 8;
            int parentId = *(int*)(pStbTag + 0x48);
            IntPtr pStbElem = IntPtr.Zero;
            if (tagById.TryGetValue(parentId, out IntPtr pParentTag))
            {
                string parentFile = ReadCStringW(pParentTag + 0x0C);
                string stbCaption = ReadCStringW(pStbTag + 0x10);
                string parentPath = Path.Combine(ws.ProjectDir, parentFile);
                IntPtr pLd = IntPtr.Zero;
                bool opened;
                if (parentFile.EndsWith(".FB", StringComparison.OrdinalIgnoreCase) && _fnLoadFB != null)
                {
                    IntPtr pUd = _fnLoadFB(MakeByValCStringW(Path.GetFileNameWithoutExtension(parentFile)));
                    if (pUd != IntPtr.Zero)
                    {
                        IntPtr pInner = *(IntPtr*)(pUd + 0x38);
                        if (pInner != IntPtr.Zero) pLd = *(IntPtr*)(pInner + 0x6C);
                    }
                    opened = pLd != IntPtr.Zero;
                }
                else
                {
                    if (File.Exists(parentPath))
                    {
                        pLd = CreateLDData();
                        opened = BaseDataOpen(pLd, parentPath);
                    }
                    else opened = false;
                }
                if (opened)
                {
                    var fnFindStb = (delegate* unmanaged[Thiscall]<IntPtr, IntPtr, IntPtr>)GetVSlot(pLd, 92);
                    pStbElem = fnFindStb(pLd, MakeByValCStringW(stbCaption));
                }
            }

            if (pStbElem != IntPtr.Zero)
            {
                *(int*)(pStbTag + 0x3C) = *(int*)(pStbElem + 4);
                *(int*)(pStbTag + 0x40) = *(int*)(pStbElem + 8);
                IntPtr strA = IntPtr.Zero, strB = IntPtr.Zero;
                ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr*, IntPtr*>)GetVSlot(pStbElem, 70))(pStbElem, &strA);
                ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr*, IntPtr*>)GetVSlot(pStbElem, 71))(pStbElem, &strB);
                ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr*, IntPtr*, IntPtr, IntPtr, int>)GetVSlot(cst, 9))(cst, &strA, &strB, pStbTag, pParentTag);
                CStringDtorW((IntPtr)(&strA));
                CStringDtorW((IntPtr)(&strB));
            }
            else
            {
                IntPtr next = *(IntPtr*)(stbNode + 0);
                IntPtr prev = *(IntPtr*)(stbNode + 4);
                if (prev != IntPtr.Zero) *(IntPtr*)(prev + 0) = next;
                else pFileList->pNodeHead = next;
                if (next != IntPtr.Zero) *(IntPtr*)(next + 4) = prev;
                else pFileList->pNodeTail = prev;
                pFileList->nCount--;
            }
        }

        ((delegate* unmanaged[Thiscall]<IntPtr, int, void>)GetVSlot(cst, 61))(cst, encCode);

        IntPtr sentinel = Marshal.AllocHGlobal(64);
        IntPtr pStbStdList = Marshal.AllocHGlobal(32);
        try
        {
            new Span<byte>((void*)sentinel, 64).Clear();
            *(IntPtr*)(sentinel + 0) = sentinel;
            *(IntPtr*)(sentinel + 4) = sentinel;
            new Span<byte>((void*)pStbStdList, 32).Clear();
            *(IntPtr*)(pStbStdList + 0x14) = sentinel;
            *(int*)(pStbStdList + 0x18) = 0;

            IntPtr hcpXmlCStr = MakeByValCStringW(session.TempPlainXmlPath);
            var fnStCompileAll = (delegate* unmanaged[Thiscall]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, int, IntPtr*, int, int, int, int, int>)GetVSlot(cst, 42);
            int stOk = fnStCompileAll(cst, (IntPtr)pFileList, session.Dmc, session.InsQueryer, pStbStdList, 0, &hcpXmlCStr, encCode, md5Ver, session.ModuleType, 1);
            CStringDtorW((IntPtr)(&hcpXmlCStr));

            int outCount = *(int*)(pStbStdList + 0x18);
            if (outCount > 0)
            {
                int idx = 0;
                for (IntPtr dn = *(IntPtr*)sentinel; dn != sentinel && dn != IntPtr.Zero && idx < 50; dn = *(IntPtr*)dn, idx++)
                {
                    stDiagnosticsOut.Add(new
                    {
                        pou = ReadCStringW(dn + 0x08),
                        location = ReadCStringW(dn + 0x0C),
                        line = *(int*)(dn + 0x10),
                        code = *(int*)(dn + 0x14),
                        message = ReadCStringW(dn + 0x18)
                    });
                }
            }
            return stOk;
        }
        finally
        {
            Marshal.FreeHGlobal(pStbStdList);
            Marshal.FreeHGlobal(sentinel);
        }
    }

    private sealed record ErrorEntry(int Page, int Level, string Severity, string Message);

    private List<ErrorEntry> CollectErrorCenterMessages(out string? summaryLine, out int errorCount, out int warningCount)
    {
        var list = new List<ErrorEntry>();
        summaryLine = null;
        errorCount = 0;
        warningCount = 0;

        IntPtr errBuf = Marshal.AllocHGlobal(256);
        try
        {
            for (int page = 0; page <= 3; page++)
            {
                for (int idx = 0; idx < 200; idx++)
                {
                    new Span<byte>((void*)errBuf, 256).Clear();
                    _fnTagErrCtor(errBuf);
                    int got = _fnGetErrMsgW(idx, page, errBuf);
                    if (got == 0)
                    {
                        _fnTagErrDtor(errBuf);
                        break;
                    }
                    string rawText = ReadCStringW(errBuf + 0x14).Trim();
                    int level = *(int*)(errBuf + 0x18);
                    _fnTagErrDtor(errBuf);

                    if (string.IsNullOrEmpty(rawText)) continue;

                    string severity = level switch
                    {
                        1 => "error",
                        3 => "warning",
                        _ => "info"
                    };

                    if (rawText.StartsWith("统计", StringComparison.Ordinal))
                    {
                        summaryLine = rawText;
                        Match mErr = Regex.Match(rawText, @"\((\d+)\)\s*错误");
                        if (mErr.Success && int.TryParse(mErr.Groups[1].Value, out int parsedErr))
                            errorCount = Math.Max(errorCount, parsedErr);
                    }
                    else if (level == 1)
                    {
                        errorCount++;
                    }
                    else if (level == 3)
                    {
                        warningCount++;
                    }

                    list.Add(new ErrorEntry(page, level, severity, rawText));
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(errBuf);
        }

        return list;
    }

    private object ReadH530StructDetails(string structName)
    {
        IntPtr pStru = _fnLoadStru(MakeByValCStringW(structName));
        if (pStru == IntPtr.Zero)
            return new { name = structName, members = Array.Empty<object>() };

        IntPtr pInfoData = pStru + 0x34;
        int cnt = ((delegate* unmanaged[Thiscall]<IntPtr, int>)GetVSlot(pInfoData, 1))(pInfoData);
        var members = new List<object>(Math.Max(cnt, 0));
        for (int i = 0; i < cnt; i++)
        {
            IntPtr pVi = ((delegate* unmanaged[Thiscall]<IntPtr, int, IntPtr>)GetVSlot(pInfoData, 2))(pInfoData, i);
            if (pVi == IntPtr.Zero) continue;
            members.Add(new
            {
                name = CallVarInfoStrGetter(pVi, 1),
                dataType = CallVarInfoStrGetter(pVi, 19),
                initValue = CallVarInfoStrGetter(pVi, 5),
                comment = CallVarInfoStrGetter(pVi, 3)
            });
        }
        return new { name = structName, memberCount = members.Count, members };
    }

    private object ReadH530GlobalVariables(XDocument doc)
    {
        var globals = new List<object>();
        var tableNames = GetAllH530VarTableNames(doc);
        foreach (string tblName in tableNames)
        {
            IntPtr pGvt = _fnLoadVarTbl(MakeByValCStringW(tblName));
            if (pGvt == IntPtr.Zero) continue;
            IntPtr pInfoData = pGvt + 0x34;
            int cnt = ((delegate* unmanaged[Thiscall]<IntPtr, int>)GetVSlot(pInfoData, 1))(pInfoData);
            for (int i = 0; i < cnt; i++)
            {
                IntPtr pVi = ((delegate* unmanaged[Thiscall]<IntPtr, int, IntPtr>)GetVSlot(pInfoData, 2))(pInfoData, i);
                if (pVi == IntPtr.Zero) continue;
                int attr = ((delegate* unmanaged[Thiscall]<IntPtr, int>)GetVSlot(pVi, 9))(pVi);
                globals.Add(new
                {
                    tableName = tblName,
                    name = CallVarInfoStrGetter(pVi, 1),
                    dataType = CallVarInfoStrGetter(pVi, 19),
                    softElem = CallVarInfoStrGetter(pVi, 13),
                    retain = attr == 2,
                    initValue = CallVarInfoStrGetter(pVi, 5),
                    comment = CallVarInfoStrGetter(pVi, 3)
                });
            }
        }

        var fbInstances = new List<object>();
        IntPtr pFbi = _fnGetFbInstTbl != null ? _fnGetFbInstTbl() : IntPtr.Zero;
        if (pFbi != IntPtr.Zero)
        {
            IntPtr pInfoData = pFbi + 0x34;
            int cnt = ((delegate* unmanaged[Thiscall]<IntPtr, int>)GetVSlot(pInfoData, 1))(pInfoData);
            for (int i = 0; i < cnt; i++)
            {
                IntPtr pVi = ((delegate* unmanaged[Thiscall]<IntPtr, int, IntPtr>)GetVSlot(pInfoData, 2))(pInfoData, i);
                if (pVi == IntPtr.Zero) continue;
                fbInstances.Add(new
                {
                    name = CallVarInfoStrGetter(pVi, 1),
                    fbType = CallVarInfoStrGetter(pVi, 19),
                    comment = CallVarInfoStrGetter(pVi, 3)
                });
            }
        }

        return new
        {
            tableCount = tableNames.Count,
            tables = tableNames,
            globalCount = globals.Count,
            globals,
            fbInstanceCount = fbInstances.Count,
            fbInstances
        };
    }

    private static object ReadH123USymbols(IntPtr dmc)
    {
        var symbols = new List<object>();
        IntPtr gvtList = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr>)GetVSlot(dmc, 19))(dmc);
        if (gvtList != IntPtr.Zero)
        {
            int cnt = ((delegate* unmanaged[Thiscall]<IntPtr, int>)GetVSlot(gvtList, 13))(gvtList);
            var fnGetAt = (delegate* unmanaged[Thiscall]<IntPtr, int, IntPtr>)GetVSlot(gvtList, 14);
            for (int i = 0; i < cnt; i++)
            {
                IntPtr item = fnGetAt(gvtList, i);
                if (item == IntPtr.Zero) continue;
                string name = CallCStringGetter(item, 7);
                string addr = CallCStringGetter(item, 8);
                string comment = CallCStringGetter(item, 10);
                if (string.IsNullOrEmpty(name) && string.IsNullOrEmpty(addr) && string.IsNullOrEmpty(comment))
                    continue;
                symbols.Add(new { name, softElem = addr, comment });
            }
        }
        return new { symbolCount = symbols.Count, symbols };
    }

    private void ClearUdMembers(IntPtr pTypeData)
    {
        IntPtr pInfoData = pTypeData + 0x34;
        int cnt = ((delegate* unmanaged[Thiscall]<IntPtr, int>)GetVSlot(pInfoData, 1))(pInfoData);
        var fnRemoveAt = (delegate* unmanaged[Thiscall]<IntPtr, int, void>)GetVSlot(pInfoData, 4);
        for (int i = cnt - 1; i >= 0; i--)
            fnRemoveAt(pInfoData, i);
    }

    private void AddUdMember(IntPtr pTypeData, int idx, string memName, string memType, int fbVarKind, string initVal, string comment)
    {
        IntPtr pInfoData = pTypeData + 0x34;
        IntPtr pInner = *(IntPtr*)(pTypeData + 0x38);
        IntPtr pMemInfo = ((delegate* unmanaged[Thiscall]<IntPtr, int, IntPtr>)GetVSlot(pInfoData, 3))(pInfoData, idx);
        int dt = _fnGetDataTypeByName(MakeByValCStringW(memType));
        ((delegate* unmanaged[Thiscall]<IntPtr, int, IntPtr, void>)GetVSlot(pInner, 21))(pInner, idx, MakeByValCStringW(memName));
        ((delegate* unmanaged[Thiscall]<IntPtr, int, IntPtr, void>)GetVSlot(pMemInfo, 22))(pMemInfo, dt, MakeByValCStringW(memType));
        if (!string.IsNullOrEmpty(initVal))
            ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, void>)GetVSlot(pMemInfo, 6))(pMemInfo, MakeByValCStringW(initVal));
        if (!string.IsNullOrEmpty(comment))
            ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, void>)GetVSlot(pMemInfo, 4))(pMemInfo, MakeByValCStringW(comment));
        if (fbVarKind >= 0)
            ((delegate* unmanaged[Thiscall]<IntPtr, int, int, void>)GetVSlot(pInner, 41))(pInner, idx, fbVarKind);
    }

    private void CommitH530GlobalVarTable(IntPtr pGvt, string mainVarPath)
    {
        if (_fnClearVarTblOrder != null) _fnClearVarTblOrder();
        if (_fnAddVarTblName != null) _fnAddVarTblName(MakeByValCStringW("MainVar"));
        if (_fnUpdateVarAliasElem != null) _fnUpdateVarAliasElem();
        long prjInfoZero = 0;
        int allocErr = 0;
        if (_fnAllocUdVarAddr3 != null) _fnAllocUdVarAddr3(0, &prjInfoZero, &allocErr);
        if (_fnSaveVarIdInfo != null) _fnSaveVarIdInfo();
        if (!BaseDataSave(pGvt, mainVarPath))
            throw new InvalidOperationException($"Failed to save MainVar.gvt at '{mainVarPath}'.");
    }

    private static void UpsertBitComment(IntPtr pBitComm, string addr, string comment)
    {
        var fnUpdate = (delegate* unmanaged[Thiscall]<IntPtr, IntPtr, IntPtr, int>)GetVSlot(pBitComm, 10);
        if (fnUpdate(pBitComm, MakeByValCStringW(addr), MakeByValCStringW(comment)) == 0)
        {
            var fnAdd = (delegate* unmanaged[Thiscall]<IntPtr, IntPtr, IntPtr, int>)GetVSlot(pBitComm, 14);
            fnAdd(pBitComm, MakeByValCStringW(addr), MakeByValCStringW(comment));
        }
    }

    private void SyncH530Libraries(string projectDir)
    {
        if (_fnImportLib == null || _fnSyncLibToSys == null) return;

        string sysLibDir = Path.Combine(AutoShopDir, "sys", "SysLib");
        if (Directory.Exists(sysLibDir))
        {
            foreach (string fePath in Directory.GetFiles(sysLibDir, "*.fe"))
            {
                IntPtr errCS = MakeByValCStringW("");
                IntPtr pLib = _fnImportLib(MakeByValCStringW(fePath), &errCS, 0, 1, 0);
                CStringDtorW((IntPtr)(&errCS));
                if (pLib != IntPtr.Zero)
                    _fnSyncLibToSys(pLib, 1);
            }
        }

        if (Directory.Exists(projectDir))
        {
            foreach (string flibPath in Directory.GetFiles(projectDir, "*.flib"))
            {
                IntPtr errCS = MakeByValCStringW("");
                IntPtr pLib = _fnImportLib(MakeByValCStringW(flibPath), &errCS, 1, 0, 0);
                CStringDtorW((IntPtr)(&errCS));
                if (pLib != IntPtr.Zero)
                    _fnSyncLibToSys(pLib, 1);
            }
        }
    }

    private void ApplyGcmAddrRange(IntPtr hwQ)
    {
        GcmAddrRange16 range = new() { F0 = 0x02200000, F1 = 0x02FFFFFF, F2 = 0x02000000, F3 = 0x021FFFFF };
        ((delegate* unmanaged[Thiscall]<IntPtr, GcmAddrRange16*, void>)GetVSlot(hwQ, 29))(hwQ, &range);
        if (_fnSetGcmAddrRange != null)
            _fnSetGcmAddrRange(range);
    }

    private (IntPtr HwQ, IntPtr InsQ, int ModType) InitHardwareAndInstructionQueryers(string hwDllFullPath)
    {
        if (!File.Exists(hwDllFullPath))
            throw new FileNotFoundException($"AutoShop device DLL not found: {hwDllFullPath}", hwDllFullPath);

        IntPtr hDevDll = LoadLibraryW(hwDllFullPath);
        int modType = 0, modXmlLen = 0;
        if (hDevDll != IntPtr.Zero)
        {
            var fnGetModId = (delegate* unmanaged[Cdecl]<int*, int*, IntPtr>)GetProcAddress(hDevDll, "GetModuleIdentifier");
            if (fnGetModId != null)
                fnGetModId(&modType, &modXmlLen);
        }

        int out1 = 0, out2 = 0;
        var fnInitHwIns = (delegate* unmanaged[Thiscall]<IntPtr, IntPtr, int*, int*, int, int>)GetVSlot(_qCreater, 1);
        fnInitHwIns(_qCreater, MakeByValCStringW(hwDllFullPath), &out1, &out2, 1);
        IntPtr hwQ = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr>)GetVSlot(_qCreater, 8))(_qCreater);
        IntPtr insQ = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr>)GetVSlot(_qCreater, 9))(_qCreater);
        return (hwQ, insQ, modType);
    }

    private MfcCListHeader LoadNativeFileListFromPlainXml(string plainXmlPath)
    {
        IntPtr projQ;
        fixed (char* pXml = plainXmlPath)
            projQ = ((delegate* unmanaged[Thiscall]<IntPtr, char*, IntPtr>)GetVSlot(_qCreater, 3))(_qCreater, pXml);

        MfcCListHeader list = new() { nBlockSize = 10 };
        fixed (char* pSec = "project/file")
            ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, char*, int>)GetVSlot(projQ, 0))(projQ, (IntPtr)(&list), pSec);
        return list;
    }

    private IntPtr CreateDataManageCenter(string hcpPath, string hwDllFullPath)
    {
        IntPtr dmc = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr>)GetVSlot(_pubMgr, 11))(_pubMgr);
        fixed (char* pHcp = hcpPath)
            ((delegate* unmanaged[Thiscall]<IntPtr, char*, void>)GetVSlot(dmc, 3))(dmc, pHcp);

        IntPtr hwStr = MakeByValCStringW(hwDllFullPath);
        ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, void>)GetVSlot(dmc, 39))(dmc, (IntPtr)(&hwStr));
        CStringDtorW((IntPtr)(&hwStr));
        return dmc;
    }

    private static readonly byte[] DefaultH123UDeviceTableBytes = Convert.FromHexString(
        "4175746f53686f70000000000000000000000000322e300000362e30000000636c516f62747161" +
        "000000000000000000000000000000000000000000000000000000000000000000000000000000" +
        "000000000000000000000000000000000000000000000000000000000000000000000000000000" +
        "000000000000000000000000000400ffff01000800434c56544974656d00000000010000000000" +
        "000000000001800100000001000000000000000000000180020000000100000000000000000000" +
        "018002000000010000000000000000000005000000000000000000620100000000000000000000" +
        "62010000000000000000000062010000000000000000000062010000000000000000000062010000");

    private void SetArchitectureFlag(bool isH530)
    {
        if (_pBaseDataIsH530 != null)
            *_pBaseDataIsH530 = isH530 ? 1 : 0;
        if (_fnSetFileSysVer != null)
            _fnSetFileSysVer(MakeByValCStringW(isH530 ? "5.03" : "6.0"));
        if (_fnSetLdProdVer != null)
            _fnSetLdProdVer(MakeByValCStringW(isH530 ? "6.2" : "2.6"));
    }

    private void SetProjectEncodingAndAuth(string enc, string authCode)
    {
        if (_fnSetProjEncodingFormat != null)
        {
            int encEnum = enc.Equals("UTF-8", StringComparison.OrdinalIgnoreCase) || enc.Equals("UTF8", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            _fnSetProjEncodingFormat(encEnum);
        }
        // CElementEntityMgr vtable slot 29 is SetAuthorityCode (serialized into v6.2 .LD/.ST/.FB/.FC headers/tails).
        // Must match the project's <AuthorityCode> ("" for standard projects) so AutoShop GUI opens files with 0 auth-key mismatch dialogs.
        var fnSetAuthCode = (delegate* unmanaged[Thiscall]<IntPtr, IntPtr, void>)GetVSlot(_elemMgr, 29);
        fnSetAuthCode(_elemMgr, MakeByValCStringW(authCode ?? ""));
    }

    private IntPtr CreateLDData() => ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr>)GetVSlot(_elemMgr, 2))(_elemMgr);
    private IntPtr CreateILData() => ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr>)GetVSlot(_elemMgr, 20))(_elemMgr);
    private IntPtr CreateSTData() => ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr>)GetVSlot(_elemMgr, 21))(_elemMgr);

    private static bool BaseDataOpen(IntPtr pData, string filePath)
    {
        var fn = (delegate* unmanaged[Thiscall]<IntPtr, char*, int, int>)GetVSlot(pData, 5);
        fixed (char* p = filePath) return fn(pData, p, 0) != 0;
    }

    private static bool BaseDataSave(IntPtr pData, string filePath)
    {
        var fn = (delegate* unmanaged[Thiscall]<IntPtr, char*, int, int>)GetVSlot(pData, 6);
        fixed (char* p = filePath) return fn(pData, p, 0) != 0;
    }

    private static void TextDataSetText(IntPtr pTextData, string text)
    {
        var fn = (delegate* unmanaged[Thiscall]<IntPtr, char*, void>)GetVSlot(pTextData, 11);
        fixed (char* p = text) fn(pTextData, p);
    }

    private static string TextDataGetText(IntPtr pTextData) => ReadCStringW(pTextData + 0x34);

    private static string CallVarInfoStrGetter(IntPtr pVi, int slot)
    {
        IntPtr cs = IntPtr.Zero;
        ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr*, IntPtr*>)GetVSlot(pVi, slot))(pVi, &cs);
        string val = ReadCStringW((IntPtr)(&cs));
        CStringDtorW((IntPtr)(&cs));
        // AutoShop internally stores '(' / ')' in struct member comments as 0x03 / 0x04
        if (slot == 3 && (val.Contains('\u0003') || val.Contains('\u0004')))
            val = val.Replace('\u0003', '(').Replace('\u0004', ')');
        return val;
    }

    private static string CallCStringGetter(IntPtr obj, int slot)
    {
        IntPtr cs = IntPtr.Zero;
        ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr*, IntPtr*>)GetVSlot(obj, slot))(obj, &cs);
        string val = ReadCStringW((IntPtr)(&cs));
        CStringDtorW((IntPtr)(&cs));
        return val;
    }

    private static void SetItemWStr(IntPtr obj, int slot, string val)
    {
        var fn = (delegate* unmanaged[Thiscall]<IntPtr, char*, void>)GetVSlot(obj, slot);
        fixed (char* p = val) fn(obj, p);
    }

    private static string NormalizeBoolInitValue(string dataType, string initVal)
    {
        if (string.IsNullOrWhiteSpace(initVal)) return "";
        if (dataType.Equals("BOOL", StringComparison.OrdinalIgnoreCase) ||
            dataType.Equals("BIT", StringComparison.OrdinalIgnoreCase))
        {
            string t = initVal.Trim();
            if (t.Equals("TRUE", StringComparison.OrdinalIgnoreCase) || t.Equals("ON", StringComparison.OrdinalIgnoreCase))
                return "1";
            if (t.Equals("FALSE", StringComparison.OrdinalIgnoreCase) || t.Equals("OFF", StringComparison.OrdinalIgnoreCase))
                return "0";
        }
        return initVal.Trim();
    }

    private static string ExtractCombinedIlFromArgs(JsonElement args)
    {
        if (args.TryGetProperty("networks", out JsonElement netArr) && netArr.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            int idx = 1;
            foreach (JsonElement net in netArr.EnumerateArray())
            {
                string? comment = GetStr(net, "comment") ?? GetStr(net, "title");
                string netIl = RequireStr(net, "il").Trim();
                if (!string.IsNullOrWhiteSpace(comment))
                {
                    string cleanComm = comment!.Trim();
                    if (!cleanComm.StartsWith("//", StringComparison.Ordinal))
                        cleanComm = "// " + cleanComm;
                    sb.Append(cleanComm).Append('\n');
                }
                else if (!netIl.StartsWith("//", StringComparison.Ordinal))
                {
                    sb.Append($"// 网络{idx}\n");
                }
                sb.Append(NormalizeIlLineEndings(netIl)).Append('\n');
                idx++;
            }
            return sb.ToString().TrimEnd();
        }

        string rawIl = RequireStr(args, "il");
        return NormalizeIlLineEndings(rawIl);
    }

    private static string NormalizeIlLineEndings(string s) =>
        s.Replace("\r\n", "\n").Replace('\r', '\n').Trim();

    private static string NormalizeIlForArchitecture(string rawIl, bool isH530)
    {
        string normalized = NormalizeIlLineEndings(rawIl);
        var lines = normalized.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            string trimmed = lines[i].TrimStart();
            if (trimmed.StartsWith("//", StringComparison.Ordinal))
                continue;

            if (isH530)
            {
                // H530 (H5U/Easy) uses ANDI instead of classic H123U ANI
                if (trimmed.StartsWith("ANI ", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.StartsWith("ANI\t", StringComparison.OrdinalIgnoreCase))
                {
                    lines[i] = "ANDI" + trimmed[3..];
                }
            }
            else
            {
                // H123U (H3U/H2U/H1U) uses ANI instead of H530 ANDI
                if (trimmed.StartsWith("ANDI ", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.StartsWith("ANDI\t", StringComparison.OrdinalIgnoreCase))
                {
                    lines[i] = "ANI" + trimmed[4..];
                }
            }
        }
        return string.Join("\n", lines);
    }

    private static string NormalizeCrLf(string s) => StTextNormalization.NormalizeStCode(s);

    private static string FindExistingOrDefault(string dir, string defaultName)
    {
        string p = Path.Combine(dir, defaultName);
        return File.Exists(p) ? p : p;
    }

    private static string FindExistingOrEmpty(string dir, string defaultName)
    {
        string p = Path.Combine(dir, defaultName);
        return File.Exists(p) ? p : "";
    }

    private static void CleanupTempXmlFiles(string projectDir)
    {
        try
        {
            foreach (string f in Directory.GetFiles(projectDir, "*.hcp.xml"))
                File.Delete(f);
            foreach (string f in Directory.GetFiles(projectDir, "*.boot.xml"))
                File.Delete(f);
        }
        catch { }
    }

    private static string DetectTrueAutoShopVersion(string exePath, string autoShopDir)
    {
        // 1. AutoShop.exe PE FileVersion is often 4.12.0.0 while its real runtime banner string is "AutoShop V4.12.0.3N"
        //    Scan all matches and pick the highest semantic version (ignoring older migration/legacy strings like V4.10.2.0).
        try
        {
            byte[] marker = Encoding.Unicode.GetBytes("AutoShop V");
            Version? bestVer = null;
            string? bestStr = null;
            using var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            const int chunkSize = 1024 * 1024;
            byte[] buf = new byte[chunkSize + 64];
            int carry = 0;
            while (true)
            {
                int read = fs.Read(buf, carry, chunkSize);
                if (read <= 0) break;
                int total = carry + read;
                ReadOnlySpan<byte> span = buf.AsSpan(0, total);
                int searchFrom = 0;
                while (searchFrom < total)
                {
                    int idx = span[searchFrom..].IndexOf(marker);
                    if (idx < 0) break;
                    int abs = searchFrom + idx;
                    int charsAvail = Math.Min(32, (total - abs) / 2);
                    string snippet = Encoding.Unicode.GetString(buf, abs, charsAvail * 2);
                    Match m = Regex.Match(snippet, @"^AutoShop V(\d+\.\d+\.\d+\.\d+)");
                    if (m.Success && Version.TryParse(m.Groups[1].Value, out Version? v))
                    {
                        if (bestVer == null || v > bestVer)
                        {
                            bestVer = v;
                            bestStr = m.Groups[1].Value;
                        }
                    }
                    searchFrom = abs + 2;
                }
                carry = Math.Min(64, total);
                Buffer.BlockCopy(buf, total - carry, buf, 0, carry);
            }
            if (!string.IsNullOrEmpty(bestStr))
                return bestStr;
        }
        catch { }

        // 2. Fallback: folder name (e.g. AutoShop_4.12.0.3)
        Match dirMatch = Regex.Match(Path.GetFileName(autoShopDir), @"(\d+\.\d+\.\d+\.\d+)");
        if (dirMatch.Success)
            return dirMatch.Groups[1].Value;

        // 3. Fallback: PE FileVersionInfo
        string? fv = FileVersionInfo.GetVersionInfo(exePath).FileVersion;
        if (!string.IsNullOrWhiteSpace(fv))
            return fv.Replace(",", ".").Replace(" ", "");

        return "4.12.0.3";
    }

    private static string RequireStr(JsonElement obj, string prop)
    {
        string? s = GetStr(obj, prop);
        if (string.IsNullOrWhiteSpace(s))
            throw new ArgumentException($"Missing required string parameter '{prop}'.");
        return s!;
    }

    private static string? GetStr(JsonElement obj, string prop)
    {
        if (obj.ValueKind != JsonValueKind.Object) return null;
        if (!obj.TryGetProperty(prop, out JsonElement p)) return null;
        return p.ValueKind switch
        {
            JsonValueKind.String => p.GetString(),
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => p.GetRawText(),
            _ => null
        };
    }

    private static bool GetBool(JsonElement obj, string prop, bool defaultValue) =>
        GetNullableBool(obj, prop) ?? defaultValue;

    private static bool? GetNullableBool(JsonElement obj, string prop)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(prop, out JsonElement p))
            return null;
        return p.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(p.GetString(), out bool b) => b,
            _ => null
        };
    }
}
