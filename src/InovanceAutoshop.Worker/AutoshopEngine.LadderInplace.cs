using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using static InovanceAutoshop.Worker.NativeInterop;

namespace InovanceAutoshop.Worker;

// convert_ladder_inplace: productized in-place native 2D-block -> 1D-element conversion.
// It opens the existing .LD data object and lets AutoShop's own native block conversion run on the
// loaded elements (never ConvIlToLd full rebuild), so EXECUTE/STB objects are not recreated and keep
// their ST code, geometry and layering. Around the conversion it adds native-version validation,
// before/after snapshots, timestamped backup, reopen verification and automatic rollback.
public sealed unsafe partial class AutoshopEngine
{
    private const string LadderInplaceAction = "convert_ladder_inplace";
    // ElementEntity.dll shipped with AutoShop 4.12.0 (2026-11-03) is still gated by sha256 below.
    // No vtable/IAT RVA is hard-bound any more: both native anchors are resolved at runtime by name:
    //  - CList<SmartPtr<CLDElement>> iteration: InterfaceMgr.dll exports GetHeadPosition / GetNext
    //    (decorated C++ names), resolved with GetProcAddress instead of reading ElementEntity's IAT;
    //  - ladder element vtables: taken from AutoShop's own element factory CreateCorrespondElem(kind, mode)
    //    (1D CLDInst/CLDCompare and 2D CLDBlock templates), then compared by pointer identity.
    private const string VerifiedElementEntitySha256 = "7601b9ec305992efa78cc756bf715fd4264c1f0bf36fa8770d550f57d7924734";
    private const string ClistHeadPosExportName = "?GetHeadPosition@?$CList@V?$SmartPtr@VCLDElement@@@Smart_ptr@@AAV12@@@QBEPAU__POSITION@@XZ";
    private const string ClistNextExportName = "?GetNext@?$CList@V?$SmartPtr@VCLDElement@@@Smart_ptr@@AAV12@@@QAEAAV?$SmartPtr@VCLDElement@@@Smart_ptr@@AAPAU__POSITION@@@Z";
    private const string CreateCorrespondElemExportName = "?CreateCorrespondElem@CLDData@@SAPAVCLDElement@@W4EnumElemType@CLDElementVar@@H@Z";
    private const int LadderElementSize = 192;
    private const int LadderConnListOffset = 0x58;
    private const int LadderElementTypeOffset = 0x20;
    // Element type codes must stay in sync with LadderStructure.LadderNativeConstants (this unsafe
    // partial cannot be linked into the platform-neutral unit test project).
    private const int LadderStbElementType = 17;
    private const int LadderInstElementType = 5;
    private const int LadderCompareContactElementType = 10;
    private const int Ladder1dHeight = 2;
    private const int LadderGeometryOffset = 0x1C;
    private const int LadderTextOffset = 0x4C;
    private const int LadderStbCodeOffset = 0x1D0;
    private const int LadderStbWidthFloatOffset = 0x1DC;
    private const int LadderStbHeightFloatOffset = 0x1E0;

    private sealed class LadderInplaceException : Exception
    {
        public string Code { get; }
        public string? Hint { get; }
        public LadderInplaceException(string code, string message, string? hint = null) : base(message)
        {
            Code = code;
            Hint = hint;
        }
    }

    private sealed class LadderNativeEnv
    {
        public long EeBase { get; init; }
        public string ElementEntityPath { get; init; } = "";
        public string ElementEntitySha256 { get; init; } = "";
        public string AutoShopVersion { get; init; } = "";
        public IntPtr FnHeadPos { get; init; }
        public IntPtr FnNext { get; init; }
        public long FnHeadPosRva { get; init; }
        public long FnNextRva { get; init; }
        // Element vtables resolved at runtime from AutoShop's own element factory templates.
        public IntPtr VtBlock2d { get; init; }
        public IntPtr VtInst1d { get; init; }
        public IntPtr VtCompareContact { get; init; }
        public long VtBlock2dRva => VtBlock2d.ToInt64() - EeBase;
        public long VtInst1dRva => VtInst1d.ToInt64() - EeBase;
        public long VtCompareContactRva => VtCompareContact.ToInt64() - EeBase;
    }

    private sealed class LadderElementRef
    {
        public IntPtr Ptr { get; init; }
        public IntPtr Handle { get; init; }
        public IntPtr Vt { get; init; }
        public int Conn { get; init; }
        public int Elem { get; init; }
        public long VtRva { get; init; }
        public int Type { get; init; }
    }

    private sealed class LadderStbSnap
    {
        public string Caption { get; set; } = "";
        public bool Found { get; set; }
        public int Conn { get; set; }
        public int Elem { get; set; }
        public string VtRva { get; set; } = "";
        public int Type { get; set; }
        public int PosX { get; set; }
        public int PosY { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public int WidthFloatBits { get; set; }
        public int HeightFloatBits { get; set; }
        public float WidthFloat { get; set; }
        public float HeightFloat { get; set; }
        public int CodeLen { get; set; }
        public string CodeSha256 { get; set; } = "";
        public string CodeHead { get; set; } = "";
        public string Signature { get; set; } = "";
        public string DataSignature { get; set; } = "";
    }

    private sealed class LadderOverlapPair
    {
        public string A { get; set; } = "";
        public string B { get; set; } = "";
    }

    private sealed class LadderSnapshot
    {
        public int ElementCount { get; set; }
        public int ConnectorCount { get; set; }
        public string IlLength { get; set; } = "0";
        public string IlSha256 { get; set; } = "";
        public Dictionary<string, int> VtCounts { get; set; } = new();
        public int TwoDBlocks { get; set; }
        public int CompareContacts { get; set; }
        public List<LadderStbSnap> Stbs { get; set; } = new();
        public int OverlapCount { get; set; }
        public List<LadderOverlapPair> Overlaps { get; set; } = new();
        public List<object>? Elements { get; set; }
        public List<(string Vt, string Text, int W, int H, int Type)> ElementGeom { get; set; } = new();
    }

    private sealed class LadderConvertItem
    {
        public int Conn { get; set; }
        public int Elem { get; set; }
        public string Kind { get; set; } = ""; // "instructionBlock" | "compareContact"
        public string OldVtRva { get; set; } = "";
        public string Text { get; set; } = "";
        public int TargetWidth { get; set; }
        public int TargetHeight { get; set; }
        public IntPtr Ptr { get; set; }
        public IntPtr Handle { get; set; }
    }

    private sealed class LadderConvertPlan
    {
        public string Direction { get; set; } = "2d_to_1d";
        public List<LadderConvertItem> Items { get; } = new();
        public List<LadderSkippedItem> Skipped { get; } = new();
        public int InstructionBlockCount => Items.Count(i => i.Kind == "instructionBlock");
        public int CompareContactCount => Items.Count(i => i.Kind == "compareContact");
    }

    // A candidate element that stays as-is: either its mnemonic has no 2D block form, or AutoShop's own
    // IL->LD converter cannot produce a 2D donor (or a reloadable height) for it. Skipped items never
    // abort the POU: they are reported alongside the converted ones.
    private sealed class LadderSkippedItem
    {
        public int Conn { get; set; }
        public int Elem { get; set; }
        public string Kind { get; set; } = "";
        public string Text { get; set; } = "";
        public string ReasonCode { get; set; } = "";
        public string Reason { get; set; } = "";
    }

    // Per-POU cache of the 1D->2D donor probes, keyed by "<kind>|<normalized instruction text>".
    // HelperBlocks holds the scratch LDData produced by AutoShop's IL->LD converter (the 2D block in it
    // is the donor transplanted onto the fresh block); it must stay alive for the whole worker lifetime.
    // Heights holds the real 2D layout height that AutoShop's loader computed when reloading the donor
    // scratch file; Unsupported records instructions that cannot be converted to a 2D block.
    private sealed class Ladder2dDonorProbe
    {
        public Dictionary<string, IntPtr> HelperBlocks { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> Heights { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Unsupported { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    // Process-lifetime element factory templates (see RequireLadderNativeEnv). Requests are handled
    // one at a time by the persistent worker, so plain fields are sufficient.
    private IntPtr _ladderTplInst1d = IntPtr.Zero;
    private IntPtr _ladderTplBlock2d = IntPtr.Zero;
    private IntPtr _ladderTplCmp1d = IntPtr.Zero;
    private IntPtr _ladderTplBlock2dCmp = IntPtr.Zero;

    private LadderNativeEnv RequireLadderNativeEnv()
    {
        ProcessModule? eeMod = null;
        foreach (ProcessModule m in Process.GetCurrentProcess().Modules)
        {
            if (m.ModuleName.Equals("ElementEntity.dll", StringComparison.OrdinalIgnoreCase)) { eeMod = m; break; }
        }
        if (eeMod == null)
            throw new LadderInplaceException("E_NATIVE_MODULE_MISSING", "ElementEntity.dll 未加载到当前 Worker 进程，无法执行原生转换。");

        string sha = Sha256FileHex(eeMod.FileName);
        string fault = Environment.GetEnvironmentVariable("INOVANCE_MCP_FAULT") ?? "";
        if (!sha.Equals(VerifiedElementEntitySha256, StringComparison.OrdinalIgnoreCase) || fault == "version_mismatch")
        {
            if (fault == "version_mismatch")
                sha = new string('0', 64) + " (simulated by INOVANCE_MCP_FAULT=version_mismatch)";
            throw new LadderInplaceException(
                "E_NATIVE_VERSION_MISMATCH",
                $"ElementEntity.dll 版本未被验证（sha256={sha}，期望 {VerifiedElementEntitySha256}）。原生转换仅对该构建验证过，已安全中止且未写入任何文件。",
                "升级 AutoShop 后需重新验证 ElementEntity.dll 并更新 VerifiedElementEntitySha256（元素 vtable 与 CList 遍历现已按工厂模板/导出名动态解析，无需再更新 RVA 常量）。");
        }

        long eeBase = eeMod.BaseAddress.ToInt64();

        // CList<SmartPtr<CLDElement>> iteration: InterfaceMgr.dll exports these decorated members, so
        // resolve them by name (GetProcAddress) instead of reading ElementEntity's IAT slots by RVA.
        IntPtr fnHead = GetProcAddress(_hIm, ClistHeadPosExportName);
        IntPtr fnNext = GetProcAddress(_hIm, ClistNextExportName);
        if (fnHead == IntPtr.Zero || fnNext == IntPtr.Zero || !IsAddressInLoadedModule(fnHead) || !IsAddressInLoadedModule(fnNext))
        {
            throw new LadderInplaceException(
                "E_NATIVE_IAT_MISMATCH",
                "InterfaceMgr.dll 未导出 CList<SmartPtr<CLDElement>>::GetHeadPosition / GetNext（或解析地址不在已加载模块内），原生遍历不可用，已安全中止。",
                "确认 InterfaceMgr.dll 与 ElementEntity.dll 来自同一 AutoShop 安装目录。");
        }

        // Element vtables come from AutoShop's own element factory instead of RVA constants:
        // CreateCorrespondElem(kind, mode) returns a fresh CLDInst (kind 5, mode 0), CLDBlock
        // (mode 1, both kinds) or CLDCompare (kind 10, mode 0); its vtable pointer is then the
        // canonical identity every comparison below uses.
        IntPtr fnCreateElemPtr = GetProcAddress(_hIm, CreateCorrespondElemExportName);
        if (fnCreateElemPtr == IntPtr.Zero)
        {
            throw new LadderInplaceException(
                "E_NATIVE_TEMPLATE_MISMATCH",
                "InterfaceMgr.dll 未导出 CLDData::CreateCorrespondElem，无法确定梯形图元素 vtable，已中止且未写入任何文件。");
        }
        var fnCreateElem = (delegate* unmanaged[Cdecl]<int, int, IntPtr>)fnCreateElemPtr;
        // CreateCorrespondElem returns a fresh native element on every call and the worker process is
        // long-lived, so each template is fetched once per process and kept alive for later calls
        // instead of allocating (and leaking) four native elements per convert_ladder_inplace request.
        if (_ladderTplInst1d == IntPtr.Zero) _ladderTplInst1d = fnCreateElem(LadderInstElementType, 0);
        if (_ladderTplBlock2d == IntPtr.Zero) _ladderTplBlock2d = fnCreateElem(LadderInstElementType, 1);
        if (_ladderTplCmp1d == IntPtr.Zero) _ladderTplCmp1d = fnCreateElem(LadderCompareContactElementType, 0);
        if (_ladderTplBlock2dCmp == IntPtr.Zero) _ladderTplBlock2dCmp = fnCreateElem(LadderCompareContactElementType, 1);
        IntPtr tplInst1d = _ladderTplInst1d;
        IntPtr tplBlock2d = _ladderTplBlock2d;
        IntPtr tplCmp1d = _ladderTplCmp1d;
        IntPtr tplBlock2dCmp = _ladderTplBlock2dCmp;
        if (tplInst1d == IntPtr.Zero || tplBlock2d == IntPtr.Zero || tplCmp1d == IntPtr.Zero || tplBlock2dCmp == IntPtr.Zero)
        {
            throw new LadderInplaceException(
                "E_NATIVE_TEMPLATE_MISMATCH",
                $"元素工厂 CreateCorrespondElem 返回空模板（1d={tplInst1d != IntPtr.Zero}, 2d={tplBlock2d != IntPtr.Zero}, cmp1d={tplCmp1d != IntPtr.Zero}, cmp2d={tplBlock2dCmp != IntPtr.Zero}），已中止且未写入任何文件。");
        }
        IntPtr vtInst1d = Marshal.ReadIntPtr(tplInst1d);
        IntPtr vtBlock2d = Marshal.ReadIntPtr(tplBlock2d);
        IntPtr vtCmp1d = Marshal.ReadIntPtr(tplCmp1d);
        IntPtr vtBlock2dCmp = Marshal.ReadIntPtr(tplBlock2dCmp);
        bool VtInEe(IntPtr p) => p.ToInt64() >= eeBase && p.ToInt64() < eeBase + eeMod.ModuleMemorySize;
        if (!VtInEe(vtInst1d) || !VtInEe(vtBlock2d) || !VtInEe(vtCmp1d) || !VtInEe(vtBlock2dCmp)
            || vtInst1d == vtBlock2d || vtInst1d == vtCmp1d || vtCmp1d == vtBlock2d || vtBlock2d != vtBlock2dCmp
            || Marshal.ReadInt32(tplInst1d, LadderElementTypeOffset) != LadderInstElementType
            || Marshal.ReadInt32(tplCmp1d, LadderElementTypeOffset) != LadderCompareContactElementType)
        {
            throw new LadderInplaceException(
                "E_NATIVE_TEMPLATE_MISMATCH",
                $"元素工厂返回的模板未通过结构自检（vt1d=0x{vtInst1d.ToInt64() - eeBase:X}, vt2d=0x{vtBlock2d.ToInt64() - eeBase:X}, vtCmp=0x{vtCmp1d.ToInt64() - eeBase:X}, vt2dCmp=0x{vtBlock2dCmp.ToInt64() - eeBase:X}），已中止且未写入任何文件。");
        }

        return new LadderNativeEnv
        {
            EeBase = eeBase,
            ElementEntityPath = eeMod.FileName,
            ElementEntitySha256 = sha,
            AutoShopVersion = AutoShopVersion,
            FnHeadPos = fnHead,
            FnNext = fnNext,
            FnHeadPosRva = RvaOfLoadedFunction(fnHead),
            FnNextRva = RvaOfLoadedFunction(fnNext),
            VtBlock2d = vtBlock2d,
            VtInst1d = vtInst1d,
            VtCompareContact = vtCmp1d
        };
    }

    private static long RvaOfLoadedFunction(IntPtr addr)
    {
        long a = addr.ToInt64();
        foreach (ProcessModule m in Process.GetCurrentProcess().Modules)
        {
            long b = m.BaseAddress.ToInt64();
            if (a >= b && a < b + m.ModuleMemorySize) return a - b;
        }
        return 0;
    }

    private static bool IsAddressInLoadedModule(IntPtr addr)
    {
        long a = addr.ToInt64();
        foreach (ProcessModule m in Process.GetCurrentProcess().Modules)
        {
            long b = m.BaseAddress.ToInt64();
            if (a >= b && a < b + m.ModuleMemorySize) return true;
        }
        return false;
    }

    private static string Sha256Hex(string text)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    private static string Sha256FileHex(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    private static string NormalizeLineEndings(string s) => (s ?? "").Replace("\r\n", "\n").Replace('\r', '\n');

    // ---------------------------------------------------------------- element traversal

    private List<LadderElementRef> EnumerateLadderElements(IntPtr pLd, LadderNativeEnv env, out int connectorCount)
    {
        var fnGetHeadPos = (delegate* unmanaged[Thiscall]<IntPtr, IntPtr>)env.FnHeadPos;
        var fnGetNext = (delegate* unmanaged[Thiscall]<IntPtr, IntPtr*, IntPtr>)env.FnNext;
        var result = new List<LadderElementRef>();
        IntPtr connList = pLd + LadderConnListOffset;
        IntPtr connPos = fnGetHeadPos(connList);
        int connIdx = 0;
        int connGuard = 0;
        while (connPos != IntPtr.Zero && connGuard++ < 4000)
        {
            IntPtr connSlot = fnGetNext(connList, &connPos);
            if (connSlot == IntPtr.Zero) break;
            IntPtr connHandle = Marshal.ReadIntPtr(connSlot);
            IntPtr conn = connHandle == IntPtr.Zero ? IntPtr.Zero : Marshal.ReadIntPtr(connHandle, 4);
            if (conn == IntPtr.Zero) continue;

            IntPtr elemList = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr>)GetVSlot(conn, 5))(conn);
            if (elemList != IntPtr.Zero)
            {
                IntPtr elemPos = fnGetHeadPos(elemList);
                int elemIdx = 0;
                int elemGuard = 0;
                while (elemPos != IntPtr.Zero && elemGuard++ < 4000)
                {
                    IntPtr elemSlot = fnGetNext(elemList, &elemPos);
                    if (elemSlot == IntPtr.Zero) break;
                    IntPtr elemHandle = Marshal.ReadIntPtr(elemSlot);
                    IntPtr elem = elemHandle == IntPtr.Zero ? IntPtr.Zero : Marshal.ReadIntPtr(elemHandle, 4);
                    if (elem == IntPtr.Zero) continue;
                    IntPtr vt = Marshal.ReadIntPtr(elem);
                    long vtRva = vt.ToInt64() - env.EeBase;
                    int type = Marshal.ReadInt32(elem, LadderElementTypeOffset);
                    result.Add(new LadderElementRef { Ptr = elem, Handle = elemHandle, Vt = vt, Conn = connIdx, Elem = elemIdx, VtRva = vtRva, Type = type });
                    elemIdx++;
                }
            }
            connIdx++;
        }
        connectorCount = connIdx;
        return result;
    }

    private static string ReadLadderElementText(IntPtr elem)
    {
        try
        {
            IntPtr tp = Marshal.ReadIntPtr(elem, LadderTextOffset);
            return tp == IntPtr.Zero ? "" : (Marshal.PtrToStringUni(tp) ?? "");
        }
        catch
        {
            return "";
        }
    }

    private static string ShortPreview(string code, int max = 60)
    {
        string flat = NormalizeLineEndings(code).Replace("\n", "\\n");
        return flat.Length <= max ? flat : flat.Substring(0, max) + "...";
    }

    // ---------------------------------------------------------------- snapshot

    private LadderSnapshot BuildLadderSnapshot(IntPtr pLd, LadderNativeEnv env, string il, bool includeElements = false)
    {
        var snap = new LadderSnapshot
        {
            IlLength = (il ?? "").Length.ToString(CultureInfo.InvariantCulture),
            IlSha256 = Sha256Hex(il ?? "")
        };
        if (includeElements) snap.Elements = new List<object>();
        List<LadderElementRef> elems = EnumerateLadderElements(pLd, env, out int connCount);
        snap.ConnectorCount = connCount;
        snap.ElementCount = elems.Count;

        var fnFindStb = (delegate* unmanaged[Thiscall]<IntPtr, IntPtr, IntPtr>)GetVSlot(pLd, 92);
        var rects = new List<(int conn, int elem, string label, int x, int y, int w, int h)>();

        foreach (var e in elems)
        {
            string vtKey = "0x" + e.VtRva.ToString("X");
            snap.VtCounts[vtKey] = snap.VtCounts.TryGetValue(vtKey, out int c) ? c + 1 : 1;
            if (e.Vt == env.VtBlock2d) snap.TwoDBlocks++;
            if (e.Vt == env.VtCompareContact) snap.CompareContacts++;

            int f4 = Marshal.ReadInt32(e.Ptr, 0x04);
            int f8 = Marshal.ReadInt32(e.Ptr, 0x08);
            int f1c = Marshal.ReadInt16(e.Ptr, 0x1C);
            int f1e = Marshal.ReadInt16(e.Ptr, 0x1E);
            string text = ReadLadderElementText(e.Ptr);
            snap.ElementGeom.Add((vtKey, text, f1c, f1e, e.Type));

            if (includeElements)
            {
                snap.Elements!.Add(new
                {
                    conn = e.Conn, elem = e.Elem, vtRva = vtKey, type = e.Type,
                    x = f4, y = f8, width = f1c, height = f1e,
                    caption = e.Type == LadderStbElementType ? CallCStringGetter(e.Ptr, 70) : "", text
                });
            }

            if (e.Type != 0 && e.Type != 255 && f1c > 0 && f1e > 0 && f4 > 0)
                rects.Add((e.Conn, e.Elem, e.Type == LadderStbElementType ? (CallCStringGetter(e.Ptr, 70)) : text, f4, f8, f1c, f1e));

            if (e.Type == LadderStbElementType)
            {
                string caption = CallCStringGetter(e.Ptr, 70);
                IntPtr pStb = fnFindStb(pLd, MakeByValCStringW(caption));
                string code = "";
                bool found = pStb != IntPtr.Zero;
                if (found)
                {
                    try { code = CallCStringGetter(pStb, 71); } catch { code = ""; }
                }
                int wBits = Marshal.ReadInt32(e.Ptr, LadderStbWidthFloatOffset);
                int hBits = Marshal.ReadInt32(e.Ptr, LadderStbHeightFloatOffset);
                float wf = BitConverter.Int32BitsToSingle(wBits);
                float hf = BitConverter.Int32BitsToSingle(hBits);
                string codeSha = Sha256Hex(code);
                snap.Stbs.Add(new LadderStbSnap
                {
                    Caption = caption,
                    Found = found,
                    Conn = e.Conn,
                    Elem = e.Elem,
                    VtRva = vtKey,
                    Type = e.Type,
                    PosX = f4,
                    PosY = f8,
                    Width = f1c,
                    Height = f1e,
                    WidthFloatBits = wBits,
                    HeightFloatBits = hBits,
                    WidthFloat = wf,
                    HeightFloat = hf,
                    CodeLen = code.Length,
                    CodeSha256 = codeSha,
                    CodeHead = ShortPreview(code),
                    Signature = string.Join("|", new object[]
                    {
                        caption, vtKey, e.Type, f4, f8, f1c, f1e,
                        wBits.ToString("X8"), hBits.ToString("X8"), code.Length, codeSha
                    }),
                    DataSignature = string.Join("|", new object[]
                    {
                        caption, vtKey, e.Type, f1c, f1e,
                        wBits.ToString("X8"), hBits.ToString("X8"), code.Length, codeSha
                    })
                });
            }
        }

        for (int i = 0; i < rects.Count; i++)
        {
            for (int j = i + 1; j < rects.Count; j++)
            {
                var a = rects[i];
                var b = rects[j];
                if (a.x < b.x + b.w && b.x < a.x + a.w && a.y < b.y + b.h && b.y < a.y + a.h)
                {
                    snap.Overlaps.Add(new LadderOverlapPair
                    {
                        A = $"c{a.conn}e{a.elem}:{a.label}",
                        B = $"c{b.conn}e{b.elem}:{b.label}"
                    });
                }
            }
        }
        snap.OverlapCount = snap.Overlaps.Count;
        return snap;
    }

    private static object SnapshotToDto(LadderSnapshot s, bool includeElements)
    {
        return new
        {
            elementCount = s.ElementCount,
            connectorCount = s.ConnectorCount,
            ilLength = long.TryParse(s.IlLength, out long ilLen) ? ilLen : 0,
            ilSha256 = s.IlSha256,
            vtCounts = s.VtCounts,
            twoDBlocks = s.TwoDBlocks,
            compareContacts = s.CompareContacts,
            stbCount = s.Stbs.Count,
            stbs = s.Stbs.Select(x => new
            {
                caption = x.Caption,
                found = x.Found,
                conn = x.Conn,
                elem = x.Elem,
                vtRva = x.VtRva,
                type = x.Type,
                x = x.PosX,
                y = x.PosY,
                width = x.Width,
                height = x.Height,
                widthFloat = x.WidthFloat,
                heightFloat = x.HeightFloat,
                widthFloatBits = "0x" + x.WidthFloatBits.ToString("X8"),
                heightFloatBits = "0x" + x.HeightFloatBits.ToString("X8"),
                codeLen = x.CodeLen,
                codeSha256 = x.CodeSha256,
                codeHead = x.CodeHead
            }).ToList(),
            rectOverlapPairs = s.OverlapCount,
            rectOverlapSample = s.Overlaps.Take(10).Select(o => new { a = o.A, b = o.B }).ToList(),
            rectOverlapNote = "元素矩形相交对（heuristic，仅作转化前后回归对比；健康工程本身也非 0，不作为健康门槛）",
            elements = s.Elements
        };
    }

    // Baseline health focuses on the EXECUTE/STB objects themselves: an empty ST code body or a
    // reset/degenerate geometry means the POU was already damaged by a previous IL->LD rebuild, and
    // converting such a baseline would only launder the damage. Raw element-rectangle overlap is NOT
    // used as a gate: AutoShop's own healthy auto-layout already lets an EXECUTE box rectangle touch
    // the feeding instruction of its rung and neighbouring columns, so that heuristic is only
    // reported as a before/after regression indicator.
    private static List<string> EvaluateBaselineHealth(LadderSnapshot snap)
    {
        var reasons = new List<string>();
        foreach (var s in snap.Stbs)
        {
            if (!s.Found) reasons.Add($"STB {s.Caption} 对象未找到");
            else if (s.CodeLen == 0) reasons.Add($"STB {s.Caption} 代码为空（长度 0）");
            if (s.Width <= 0 || s.Height <= 0) reasons.Add($"STB {s.Caption} 几何非法（width={s.Width}, height={s.Height}）");
            if (!(s.WidthFloat > 0f) || float.IsNaN(s.WidthFloat) || !(s.HeightFloat > 0f) || float.IsNaN(s.HeightFloat))
                reasons.Add($"STB {s.Caption} 显示尺寸浮点非法（{s.WidthFloat}, {s.HeightFloat}）");
        }
        return reasons;
    }

    // ---------------------------------------------------------------- conversion plan / apply

    // 1D -> 2D only covers instructions that AutoShop's own IL->LD converter can actually emit as a
    // 2D block. Labels, contact/coil mnemonics and the instructions listed here have no 2D block form
    // and stay 1D elements; they are recorded as skipped instead of aborting the whole POU. Anything
    // not listed here is still probed per instruction (see Prepare1dTo2dPlan) and skipped when
    // AutoShop's converter cannot build a donor 2D block for it.
    // (2D -> 1D keeps the native 1D template path for every existing 2D block, so this filter is only
    // used for the 1D -> 2D plan.)
    private static readonly HashSet<string> Ladder1dTo2dUnsupportedMnemonics = new(StringComparer.OrdinalIgnoreCase)
    {
        "LBL", "SET", "RST", "CALL", "CJ", "ZRST", "PLS", "PLF", "ALT"
    };

    private static bool Is1dTo2dConvertibleInstructionBlock(IntPtr elem, out string unsupportedMnemonic)
    {
        unsupportedMnemonic = "";
        if (!IsInlineConvertibleInstructionBlock(elem)) return false;
        string text = ReadLadderElementText(elem).Trim();
        int n = 0;
        while (n < text.Length && (char.IsLetterOrDigit(text[n]) || text[n] == '_')) n++;
        if (n == 0) return false;
        string mnemonic = text.Substring(0, n);
        if (Ladder1dTo2dUnsupportedMnemonics.Contains(mnemonic))
        {
            unsupportedMnemonic = mnemonic;
            return false;
        }
        return true;
    }

    private LadderConvertPlan BuildConvertPlan(List<LadderElementRef> elems, LadderNativeEnv env, string direction = "2d_to_1d")
    {
        var plan = new LadderConvertPlan { Direction = direction };
        if (direction == "1d_to_2d")
        {
            foreach (var e in elems)
            {
                if (e.Vt != env.VtCompareContact && e.Vt != env.VtInst1d) continue;
                string text = ReadLadderElementText(e.Ptr);
                if (string.IsNullOrWhiteSpace(text)) continue;
                int origW = Math.Max(2, (int)Marshal.ReadInt16(e.Ptr, LadderGeometryOffset));
                if (e.Vt == env.VtCompareContact)
                {
                    plan.Items.Add(new LadderConvertItem
                    {
                        Conn = e.Conn, Elem = e.Elem, Kind = "compareContact",
                        OldVtRva = "0x" + e.VtRva.ToString("X"), Text = text, Ptr = e.Ptr, Handle = e.Handle,
                        TargetWidth = origW, TargetHeight = 0
                    });
                }
                else if (Is1dTo2dConvertibleInstructionBlock(e.Ptr, out string skippedMnemonic))
                {
                    plan.Items.Add(new LadderConvertItem
                    {
                        Conn = e.Conn, Elem = e.Elem, Kind = "instructionBlock",
                        OldVtRva = "0x" + e.VtRva.ToString("X"), Text = text, Ptr = e.Ptr, Handle = e.Handle,
                        TargetWidth = origW, TargetHeight = 0
                    });
                }
                else if (skippedMnemonic.Length > 0)
                {
                    plan.Skipped.Add(new LadderSkippedItem
                    {
                        Conn = e.Conn, Elem = e.Elem, Kind = "instructionBlock", Text = text.Trim(),
                        ReasonCode = "E_2D_MNEMONIC_UNSUPPORTED",
                        Reason = $"助记符 {skippedMnemonic} 无二维块形态，保持一维原样"
                    });
                }
            }
            return plan;
        }
        foreach (var e in elems)
        {
            if (e.Vt != env.VtBlock2d) continue;
            string text = ReadLadderElementText(e.Ptr);
            // Keep the block's original cell width: shrinking it (e.g. LD<> 4 -> 3 by a width
            // formula) made ConvertLdToIl return empty IL on reopen, while height 2 alone is safe
            // and is what stops the renderer from compacting rows under the block.
            int origW = Math.Max(2, (int)Marshal.ReadInt16(e.Ptr, LadderGeometryOffset));
            int targetW = origW;
            if (e.Type == LadderCompareContactElementType)
            {
                plan.Items.Add(new LadderConvertItem
                {
                    Conn = e.Conn, Elem = e.Elem, Kind = "compareContact",
                    OldVtRva = "0x" + e.VtRva.ToString("X"), Text = text, Ptr = e.Ptr, Handle = e.Handle,
                    TargetWidth = targetW, TargetHeight = Ladder1dHeight
                });
            }
            else if (IsInlineConvertibleInstructionBlock(e.Ptr))
            {
                plan.Items.Add(new LadderConvertItem
                {
                    Conn = e.Conn, Elem = e.Elem, Kind = "instructionBlock",
                    OldVtRva = "0x" + e.VtRva.ToString("X"), Text = text, Ptr = e.Ptr, Handle = e.Handle,
                    TargetWidth = targetW, TargetHeight = Ladder1dHeight
                });
            }
        }
        return plan;
    }

    private static string NormLadderBlockText(string s) =>
        new string((s ?? "").Where(c => !char.IsWhiteSpace(c)).ToArray()).ToUpperInvariant();

    // Applies the native template conversion. Target template type is validated BEFORE any
    // element memory is modified, so a mismatching build leaves the LD object untouched.
    private void ApplyConvertPlan(IntPtr pLd, LadderNativeEnv env, LadderConvertPlan plan, List<object> convertedOut,
        NativeProjectSession session, bool isH530, Ladder2dDonorProbe? probe = null)
    {
        if (plan.Direction == "1d_to_2d")
            ApplyConvertPlan1dTo2d(pLd, env, plan, convertedOut, session, isH530,
                probe ?? throw new LadderInplaceException("E_2D_HELPER_FAILED", "1d_to_2d 转换缺少二维可行性探测结果，已中止。"));
        else
            ApplyConvertPlan2dTo1d(pLd, env, plan, convertedOut);
    }

    // 1D -> 2D feasibility + native layout height probe, one scratch LD per unique (kind, instruction text).
    //
    // AutoShop only computes a 2D block's real layout height (4 for MOV-like instructions, 6 for MOD /
    // compare contacts) in its own loader. Fresh blocks created by CreateLDElement carry the 1D template
    // height 2, and saving such a file writes record height 2; the NEXT open/save by AutoShop then
    // corrupts the row/hash layout and the file can no longer be reopened. So for every unique
    // instruction AutoShop's own IL->LD converter builds a one-instruction scratch LD, which is saved,
    // reloaded once (the loader then fills in the real height) and recorded per (kind, normalized text).
    //
    // The probe is deliberately per instruction instead of converting the whole POU into a single scratch
    // file: saving+reloading a whole converted POU scratch made AutoShop's loader hang forever on some
    // element combinations (SBR_010_输入映射D in the 2027-01-01 coverage report, mask {LD<>, SUB, LD<>}),
    // while every single instruction probed cleanly on its own. It also doubles as the donor-support
    // check: when the converter cannot build a 2D donor (or its height cannot be determined) the
    // instruction is moved from plan.Items to plan.Skipped instead of aborting the whole POU.
    private void Prepare1dTo2dPlan(LadderConvertPlan plan, LadderNativeEnv env, NativeProjectSession session,
        bool isH530, Ladder2dDonorProbe probe)
    {
        for (int i = plan.Items.Count - 1; i >= 0; i--)
        {
            var item = plan.Items[i];
            int kind = item.Kind == "compareContact" ? LadderCompareContactElementType : LadderInstElementType;
            string key = kind.ToString(CultureInfo.InvariantCulture) + "|" + NormLadderBlockText(item.Text);
            if (probe.Heights.ContainsKey(key)) continue;
            if (!probe.Unsupported.TryGetValue(key, out string? failure))
            {
                failure = Probe2dDonor(probe, env, session, isH530, kind, item.Text, key);
                if (failure != null) probe.Unsupported[key] = failure;
            }
            if (failure == null) continue;
            plan.Items.RemoveAt(i);
            plan.Skipped.Add(new LadderSkippedItem
            {
                Conn = item.Conn, Elem = item.Elem, Kind = item.Kind, Text = item.Text,
                ReasonCode = "E_2D_HELPER_FAILED", Reason = failure
            });
        }
    }

    // Builds the donor scratch LD for one instruction. Returns null on success (probe.Heights and
    // probe.HelperBlocks filled in) or the failure reason; a bad instruction never throws here.
    private string? Probe2dDonor(Ladder2dDonorProbe probe, LadderNativeEnv env, NativeProjectSession session,
        bool isH530, int kind, string text, string key)
    {
        var fnConvIlToLd = (delegate* unmanaged[Thiscall]<IntPtr, IntPtr, IntPtr, int, int, int>)GetVSlot(session.Converter, 16);
        string il = Build2dDonorIl(kind, text);
        IntPtr pIl = CreateILData();
        IntPtr pHelper = CreateLDData();
        TextDataSetText(pIl, NormalizeIlForArchitecture(il, isH530));
        _fnSetCheckVar(isH530 ? 1 : 0);
        _fnClearAllErr();
        int ok = fnConvIlToLd(session.Converter, pIl, pHelper, 0, 0);
        if (ok == 0)
            return $"无法为指令 '{text}' 生成二维块（ConvIlToLd 失败：{il.Replace("\n", " / ")}），已跳过";
        if (Find2dDonorBlock(pHelper, env, kind, text) == IntPtr.Zero)
            return $"指令 '{text}' 的二维块生成器未产出 2D 块（kind={kind}），已跳过";
        // keep the scratch LD alive: the transplant later copies its donor block fields
        probe.HelperBlocks[key] = pHelper;

        string tmpDir = Path.Combine(Path.GetTempPath(), "InovanceAutoshopMcp");
        Directory.CreateDirectory(tmpDir);
        string tmpPath = Path.Combine(tmpDir, "probe2d_" + Guid.NewGuid().ToString("N") + ".LD");
        try
        {
            if (!BaseDataSave(pHelper, tmpPath) || !File.Exists(tmpPath))
                return $"无法为指令 '{text}' 生成原生二维块高度探测文件，已跳过";
            IntPtr pProbe = CreateLDData();
            if (!BaseDataOpen(pProbe, tmpPath))
                return $"无法回读指令 '{text}' 的原生二维块高度探测文件，已跳过";
            int height = 0;
            foreach (var e in EnumerateLadderElements(pProbe, env, out _))
            {
                if (e.Vt != env.VtBlock2d || e.Type != kind) continue;
                int h = Marshal.ReadInt16(e.Ptr, LadderGeometryOffset + 2);
                if (h < 4) continue;
                string et = ReadLadderElementText(e.Ptr);
                bool sameText = string.Equals(et, text, StringComparison.OrdinalIgnoreCase)
                    || NormLadderBlockText(et) == NormLadderBlockText(text);
                if (sameText) height = Math.Max(height, h);
                else if (height == 0) height = h;
            }
            if (height < 4)
                return $"无法确定指令 '{text}' 的原生二维块高度（kind={kind}），已跳过";
            probe.Heights[key] = height;
            return null;
        }
        finally
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
        }
    }

    private static string Build2dDonorIl(int kind, string text) =>
        kind == LadderCompareContactElementType
            ? (text.StartsWith("LD", StringComparison.OrdinalIgnoreCase) ? $"{text}\nOUT Y0" : $"LD M8000\n{text}\nOUT Y0")
            : $"LD M8000\n{text}";

    private IntPtr Find2dDonorBlock(IntPtr pHelper, LadderNativeEnv env, int kind, string text)
    {
        IntPtr fallback = IntPtr.Zero;
        foreach (var h in EnumerateLadderElements(pHelper, env, out _))
        {
            if (h.Vt != env.VtBlock2d || h.Type != kind) continue;
            if (fallback == IntPtr.Zero) fallback = h.Ptr;
            string ht = ReadLadderElementText(h.Ptr);
            if (string.Equals(ht, text, StringComparison.OrdinalIgnoreCase) || NormLadderBlockText(ht) == NormLadderBlockText(text))
                return h.Ptr;
        }
        return fallback;
    }

    // Native 2D -> 1D, the mirror of the 1D -> 2D transplant: create a fresh 1D element with
    // CreateLDElement(kind, 0), set its instruction text, copy the element placement / flags
    // (0x04, 0x08, 0x28) and rewrite the cell geometry to 1D (width kept, height = 2), then point
    // the element handle at the fresh object. Everything else (vtable, 2D operand cell array
    // 0x5C..0x7F, embedded lists, helper pointers) stays with the fresh 1D template, so the saved
    // LD only contains native 1D objects and the existing layout (element x/y, EXECUTE/STB boxes,
    // network order) is left untouched. Operand descriptors are rebuilt natively from the text on
    // load, so the old 2D descriptors are not copied over.
    private void ApplyConvertPlan2dTo1d(IntPtr pLd, LadderNativeEnv env, LadderConvertPlan plan, List<object> convertedOut)
    {
        var fnCreateLdElement = (delegate* unmanaged[Thiscall]<IntPtr, int, int, IntPtr>)GetVSlot(pLd, 10);
        foreach (var item in plan.Items)
        {
            int kind = item.Kind == "compareContact" ? LadderCompareContactElementType : LadderInstElementType;
            long wantVt = item.Kind == "compareContact" ? env.VtCompareContactRva : env.VtInst1dRva;
            IntPtr fresh = fnCreateLdElement(pLd, kind, 0);
            long vt = fresh == IntPtr.Zero ? -1 : Marshal.ReadIntPtr(fresh).ToInt64() - env.EeBase;
            if (fresh == IntPtr.Zero || vt != wantVt)
            {
                throw new LadderInplaceException("E_NATIVE_TEMPLATE_MISMATCH",
                    $"创建一维元素失败（kind={kind}, 期望 vtable 0x{wantVt:X}，实际 0x{vt:X}），已中止。");
            }
            byte[] freshBytes = new byte[LadderElementSize];
            byte[] oldBytes = new byte[LadderElementSize];
            Marshal.Copy(fresh, freshBytes, 0, LadderElementSize);
            Marshal.Copy(item.Ptr, oldBytes, 0, LadderElementSize);
            // keep the fresh CString slot, then set the instruction text
            Marshal.WriteInt32(fresh, LadderTextOffset, BitConverter.ToInt32(freshBytes, LadderTextOffset));
            AssignCStringW((IntPtr)(fresh + LadderTextOffset), item.Text);
            // element placement (0x04/0x08) and topology flag stay identical to the 2D block
            Marshal.WriteInt32(fresh, 0x04, BitConverter.ToInt32(oldBytes, 0x04));
            Marshal.WriteInt32(fresh, 0x08, BitConverter.ToInt32(oldBytes, 0x08));
            Marshal.WriteInt32(fresh, 0x28, BitConverter.ToInt32(oldBytes, 0x28));
            Marshal.WriteInt16(fresh, LadderGeometryOffset, (short)item.TargetWidth);
            Marshal.WriteInt16(fresh, LadderGeometryOffset + 2, (short)Ladder1dHeight);
            if (item.Handle == IntPtr.Zero)
                throw new LadderInplaceException("E_ELEMENT_HANDLE_MISSING", $"元素 c{item.Conn}e{item.Elem} 缺少 handle，无法替换。");
            Marshal.WriteIntPtr(item.Handle, 4, fresh);
            convertedOut.Add(new
            {
                conn = item.Conn, elem = item.Elem, kind = item.Kind,
                oldVtRva = item.OldVtRva, newVtRva = "0x" + wantVt.ToString("X"),
                newType = kind, text = item.Text,
                width = item.TargetWidth, height = Ladder1dHeight
            });
        }
    }

    // Native 1D -> 2D conversion. AutoShop itself has no "1D -> 2D" command (its GUI only exposes
    // "指令二维化" when inserting a new instruction), so the 2D CLDBlock for the same instruction is
    // produced by AutoShop's own IL->LD converter in a scratch LDData, then its 2D block state is
    // transplanted onto a fresh factory block (CreateLDElement(kind, 1)) that replaces the 1D
    // element in the element handle. The scratch objects stay alive for the lifetime of the worker
    // process because the block's helper-side pointers are referenced until BaseDataSave serializes
    // the block; reopening the saved file rebuilds them natively.
    // The fresh block must carry the real 2D layout height that AutoShop's own loader computes
    // (4 for MOV-like instructions, 6 for MOD / compare contacts), supplied via probe.Heights by
    // Prepare1dTo2dPlan. Leaving the factory template height 2 makes the saved LD record height
    // inconsistent with the 2D block layout, so AutoShop's next save corrupts the row/hash layout
    // and the file can no longer be reopened. The original cell width is kept from the 1D element.
    private void ApplyConvertPlan1dTo2d(IntPtr pLd, LadderNativeEnv env, LadderConvertPlan plan, List<object> convertedOut,
        NativeProjectSession session, bool isH530, Ladder2dDonorProbe probe)
    {
        var fnCreateLdElement = (delegate* unmanaged[Thiscall]<IntPtr, int, int, IntPtr>)GetVSlot(pLd, 10);
        IntPtr freshTemplate = fnCreateLdElement(pLd, LadderInstElementType, 1);
        if (freshTemplate == IntPtr.Zero || Marshal.ReadIntPtr(freshTemplate).ToInt64() - env.EeBase != env.VtBlock2dRva)
        {
            long vt = freshTemplate == IntPtr.Zero ? -1 : Marshal.ReadIntPtr(freshTemplate).ToInt64() - env.EeBase;
            throw new LadderInplaceException("E_NATIVE_TEMPLATE_MISMATCH",
                $"二维块模板类型校验失败（期望 vtable RVA 0x{env.VtBlock2dRva:X}，实际 0x{vt:X}），已中止且未修改任何元素。");
        }

        // donor scratch LDs (and the real 2D heights) come from the per-instruction probe
        IntPtr FindDonor(int kind, string text)
        {
            string key = kind.ToString(CultureInfo.InvariantCulture) + "|" + NormLadderBlockText(text);
            if (!probe.Heights.ContainsKey(key) || !probe.HelperBlocks.TryGetValue(key, out IntPtr pHelper))
                throw new LadderInplaceException("E_2D_HELPER_FAILED",
                    $"指令 '{text}' 未通过二维可行性探测或无法生成二维块，已中止。");
            IntPtr donor = Find2dDonorBlock(pHelper, env, kind, text);
            if (donor == IntPtr.Zero)
                throw new LadderInplaceException("E_2D_HELPER_FAILED",
                    $"指令 '{text}' 的二维块生成器未产出 2D 块（kind={kind}），已中止。");
            return donor;
        }

        // Byte ranges copied from the donor 2D block onto the fresh block:
        //  0x2C..0x43: instruction descriptor pointers / operand ids built by the converter
        //  0x5C..0x7F: operand cell array pointer + 2D cell layout counts
        // Everything else (vtable, element id/flags 0x04/0x08/0x28, CString slot 0x4C, embedded list
        // header 0x58, embedded vtables 0x88.., private helper ptr 0xA8) stays with the fresh object.
        foreach (var item in plan.Items)
        {
            int kind = item.Kind == "compareContact" ? LadderCompareContactElementType : LadderInstElementType;
            IntPtr donor = FindDonor(kind, item.Text);
            IntPtr fresh = fnCreateLdElement(pLd, kind, 1);
            if (fresh == IntPtr.Zero || Marshal.ReadIntPtr(fresh).ToInt64() - env.EeBase != env.VtBlock2dRva)
            {
                long vt = fresh == IntPtr.Zero ? -1 : Marshal.ReadIntPtr(fresh).ToInt64() - env.EeBase;
                throw new LadderInplaceException("E_NATIVE_TEMPLATE_MISMATCH",
                    $"创建二维块失败（kind={kind}, vtable 0x{vt:X}），已中止。");
            }
            byte[] donorBytes = new byte[LadderElementSize];
            byte[] freshBytes = new byte[LadderElementSize];
            byte[] oldBytes = new byte[LadderElementSize];
            Marshal.Copy(donor, donorBytes, 0, LadderElementSize);
            Marshal.Copy(fresh, freshBytes, 0, LadderElementSize);
            Marshal.Copy(item.Ptr, oldBytes, 0, LadderElementSize);
            Marshal.Copy(donorBytes, 0x2C, IntPtr.Add(fresh, 0x2C), 0x18);
            Marshal.Copy(donorBytes, 0x5C, IntPtr.Add(fresh, 0x5C), 0x24);
            // restore fresh CString slot, then set the instruction text
            Marshal.WriteInt32(fresh, LadderTextOffset, BitConverter.ToInt32(freshBytes, LadderTextOffset));
            AssignCStringW((IntPtr)(fresh + LadderTextOffset), item.Text);
            // keep element id / scalar flags / topology flag and the original cell width from the 1D element
            Marshal.WriteInt32(fresh, 0x04, BitConverter.ToInt32(oldBytes, 0x04));
            Marshal.WriteInt32(fresh, 0x08, BitConverter.ToInt32(oldBytes, 0x08));
            Marshal.WriteInt32(fresh, 0x28, BitConverter.ToInt32(oldBytes, 0x28));
            Marshal.WriteInt16(fresh, LadderGeometryOffset, (short)item.TargetWidth);
            string hk = kind.ToString(CultureInfo.InvariantCulture) + "|" + NormLadderBlockText(item.Text);
            if (!probe.Heights.TryGetValue(hk, out int real2dHeight) || real2dHeight < 4)
                throw new LadderInplaceException("E_2D_HELPER_FAILED",
                    $"无法确定指令 '{item.Text}' 的原生二维块高度（kind={kind}），已中止。");
            Marshal.WriteInt16(fresh, LadderGeometryOffset + 2, (short)real2dHeight);
            if (item.Handle == IntPtr.Zero)
                throw new LadderInplaceException("E_ELEMENT_HANDLE_MISSING", $"元素 c{item.Conn}e{item.Elem} 缺少 handle，无法替换。");
            Marshal.WriteIntPtr(item.Handle, 4, fresh);
            convertedOut.Add(new
            {
                conn = item.Conn, elem = item.Elem, kind = item.Kind,
                oldVtRva = item.OldVtRva, newVtRva = "0x" + env.VtBlock2dRva.ToString("X"),
                newType = kind, text = item.Text,
                width = (int)Marshal.ReadInt16(fresh, LadderGeometryOffset),
                height = (int)Marshal.ReadInt16(fresh, LadderGeometryOffset + 2)
            });
        }
    }

    // ---------------------------------------------------------------- backup / rollback helpers

    private static bool IsFileExclusivelyLocked(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static string ResolveBackupRoot(string? backupDirArg, string projectName)
    {
        if (!string.IsNullOrWhiteSpace(backupDirArg)) return Path.GetFullPath(backupDirArg!);
        return Path.Combine(Path.GetTempPath(), "InovanceAutoshopMcp", "backups", projectName);
    }

    private static (string Dir, string BackupFile, string Sha256) CreateTimestampedBackup(
        string ldPath, string backupRoot, string stamp, string pouName, string autoShopVersion, string eeSha)
    {
        string dir = Path.Combine(backupRoot, "inplace_" + stamp);
        int suffix = 2;
        while (Directory.Exists(dir))
            dir = Path.Combine(backupRoot, "inplace_" + stamp + "_" + (suffix++));
        Directory.CreateDirectory(dir);
        string backupFile = Path.Combine(dir, Path.GetFileName(ldPath));
        File.Copy(ldPath, backupFile, overwrite: false);
        string sha = Sha256FileHex(backupFile);
        string manifest = JsonSerializer.Serialize(new
        {
            action = LadderInplaceAction,
            timestamp = stamp,
            pouName,
            sourceFile = ldPath,
            backupFile,
            sha256 = sha,
            autoShopVersion,
            elementEntitySha256 = eeSha
        }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        File.WriteAllText(Path.Combine(dir, Path.GetFileName(ldPath) + ".manifest.json"), manifest, new UTF8Encoding(false));
        return (dir, backupFile, sha);
    }

    private static void AppendAuditLine(string backupRoot, object entry)
    {
        try
        {
            Directory.CreateDirectory(backupRoot);
            string line = JsonSerializer.Serialize(entry, new JsonSerializerOptions
            {
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            });
            File.AppendAllText(Path.Combine(backupRoot, "audit.jsonl"), line + Environment.NewLine, new UTF8Encoding(false));
        }
        catch { /* audit log failure must never break the conversion result */ }
    }


    // ---------------------------------------------------------------- project write guard

    /// <summary>
    /// Snapshots every top-level file of the project directory into a temp folder before a native session
    /// runs, and restores anything that changed afterwards (except explicitly kept outputs). This exists
    /// because AutoShop's native load/save silently rewrites auxiliary index files (FCInstTbl.fci,
    /// varid.vid, varsinfo.foid) even for a read-only session.
    /// </summary>
    private sealed class ProjectWriteGuard : IDisposable
    {
        private const long MaxSnapshotBytes = 64L * 1024 * 1024;
        private readonly string _dir;
        private readonly string _backupDir;
        private readonly Dictionary<string, string> _files = new(StringComparer.OrdinalIgnoreCase);

        private ProjectWriteGuard(string dir)
        {
            _dir = dir;
            string? guardTmp = Environment.GetEnvironmentVariable(IsolatedConversionRunner.GuardTempEnvVar);
            string tempBase = !string.IsNullOrWhiteSpace(guardTmp) ? guardTmp! : Path.GetTempPath();
            _backupDir = Path.Combine(tempBase, "InovanceProjectGuard_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_backupDir);
        }

        public static ProjectWriteGuard Capture(string projectDir)
        {
            var g = new ProjectWriteGuard(Path.GetFullPath(projectDir));
            if (!Directory.Exists(g._dir)) return g;
            foreach (string f in Directory.GetFiles(g._dir, "*", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    if (new FileInfo(f).Length > MaxSnapshotBytes) continue;
                    string copy = Path.Combine(g._backupDir, Path.GetFileName(f));
                    File.Copy(f, copy, overwrite: true);
                    g._files[Path.GetFileName(f)] = copy;
                }
                catch { /* unreadable/locked file: skip snapshot rather than fail the run */ }
            }
            return g;
        }

        /// <summary>Restore changed snapshot files, skipping full paths in keepFullPaths.</summary>
        public List<string> Restore(IEnumerable<string> keepFullPaths)
        {
            var keep = new HashSet<string>(keepFullPaths, StringComparer.OrdinalIgnoreCase);
            var restored = new List<string>();
            foreach (var kv in _files)
            {
                string cur = Path.Combine(_dir, kv.Key);
                if (keep.Contains(cur)) continue;
                try
                {
                    if (!File.Exists(cur) || !Sha256FileHex(cur).Equals(Sha256FileHex(kv.Value), StringComparison.OrdinalIgnoreCase))
                    {
                        File.Copy(kv.Value, cur, overwrite: true);
                        restored.Add(kv.Key);
                    }
                }
                catch { /* best effort */ }
            }
            return restored;
        }

        /// <summary>dryRun mode: restore every changed file and delete top-level files that did not exist before.</summary>
        public List<string> RestoreExact()
        {
            var restored = Restore(Array.Empty<string>());
            foreach (string f in Directory.GetFiles(_dir, "*", SearchOption.TopDirectoryOnly))
            {
                if (_files.ContainsKey(Path.GetFileName(f))) continue;
                try { File.Delete(f); restored.Add("removed:" + Path.GetFileName(f)); } catch { }
            }
            return restored;
        }

        public void Dispose()
        {
            try { if (Directory.Exists(_backupDir)) Directory.Delete(_backupDir, recursive: true); } catch { }
        }
    }

    // ---------------------------------------------------------------- handler

    // Child-process entry point for the isolated one-shot conversion worker. The hidden action is
    // only reachable through the worker IPC and executes the raw conversion handler (never the
    // transaction wrapper, which stays in the long-lived parent worker).
    private object HandleConvertLadderInplaceChild(JsonElement args)
    {
        string fault = Environment.GetEnvironmentVariable("INOVANCE_MCP_FAULT") ?? "";
        if (string.Equals(fault, "hang_convert_child", StringComparison.Ordinal))
            Thread.Sleep(Timeout.Infinite);
        if (string.Equals(fault, "exit_convert_child", StringComparison.Ordinal))
            Environment.Exit(3);
        return HandleConvertLadderInplace(args);
    }

    private object HandleConvertLadderInplace(JsonElement args)
    {
        string projectPath = RequireStr(args, "projectPath");
        bool dryRun = GetBool(args, "dryRun", false);
        bool allowUnhealthyBaseline = GetBool(args, "allowUnhealthyBaseline", false);
        bool includeElements = GetBool(args, "includeElements", false);
        string? backupDirArg = GetStr(args, "backupDir");
        bool? packOverride = GetNullableBool(args, "packHcpp");
        bool visualVerify = GetBool(args, "visualVerify", false);
        string visualScroll = NormalizeCaptureScroll(GetStr(args, "visualScroll"));
        string directionRaw = (GetStr(args, "direction") ?? "2d_to_1d").Trim().ToLowerInvariant();
        string direction = directionRaw switch
        {
            "2d_to_1d" or "to1d" or "2d1d" => "2d_to_1d",
            "1d_to_2d" or "to2d" or "1d2d" => "1d_to_2d",
            _ => ""
        };
        if (direction.Length == 0)
        {
            return new
            {
                ok = false, action = LadderInplaceAction, errorCode = "E_ARGS",
                error = $"不支持的 direction '{directionRaw}'。", hint = "direction 仅支持 '2d_to_1d'（默认，二维块转一维指令/比较触点）或 '1d_to_2d'（一维指令/比较触点转二维块）。"
            };
        }

        var pouNames = new List<string>();
        string? single = GetStr(args, "pouName");
        if (!string.IsNullOrWhiteSpace(single)) pouNames.Add(single!.Trim());
        if (args.TryGetProperty("pouNames", out JsonElement pn) && pn.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement p in pn.EnumerateArray())
            {
                string? n = p.GetString();
                if (!string.IsNullOrWhiteSpace(n) && !pouNames.Contains(n!.Trim(), StringComparer.OrdinalIgnoreCase))
                    pouNames.Add(n!.Trim());
            }
        }
        if (pouNames.Count == 0)
            throw new LadderInplaceException("E_ARGS", "必须提供 pouName 或非空的 pouNames 数组。", "示例：{\"projectPath\":\"...\",\"pouName\":\"SBR_060_自动D\",\"dryRun\":true}");

        LadderNativeEnv env;
        try
        {
            env = RequireLadderNativeEnv();
        }
        catch (LadderInplaceException ex)
        {
            return new
            {
                ok = false, action = LadderInplaceAction, errorCode = ex.Code, error = ex.Message, hint = ex.Hint
            };
        }

        ProjectWorkspaceContext ws = HcppContainer.ResolveWorkspace(projectPath, isCreate: false, packHcppOverride: packOverride);
        XDocument doc = HcpProjectXml.LoadHcp(ws.HcpPath);
        bool isH530 = HcpProjectXml.IsH530Document(doc);
        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        string backupRoot = ResolveBackupRoot(backupDirArg, ws.ProjectName);

        var results = new List<object>();
        // Native project load/save rewrites auxiliary index files (FCInstTbl.fci, varid.vid, varsinfo.foid)
        // as a side effect. Snapshot the top-level project files so we can keep the promise: dryRun leaves
        // the project directory byte-identical, and a real run only changes the .LD files it converted.
        using var guard = ProjectWriteGuard.Capture(ws.ProjectDir);
        var session = OpenProjectSession(ws, doc, isH530);
        try
        {
            foreach (string pouName in pouNames)
            {
                results.Add(ProcessInplacePou(ws, doc, isH530, session, env, pouName, dryRun,
                    allowUnhealthyBaseline, includeElements, backupRoot, stamp, direction));
            }
        }
        finally
        {
            session.Dispose();
            try
            {
                if (dryRun)
                {
                    guard.RestoreExact();
                }
                else
                {
                    var keep = new List<string>();
                    foreach (var r in results)
                    {
                        var rt = r.GetType();
                        bool rok = (bool)(rt.GetProperty("ok")?.GetValue(r) ?? false);
                        string st = (string)(rt.GetProperty("status")?.GetValue(r) ?? "");
                        string? lp = (string?)rt.GetProperty("ldPath")?.GetValue(r);
                        if (rok && st == "converted" && !string.IsNullOrEmpty(lp)) keep.Add(lp!);
                    }
                    guard.Restore(keep);
                }
            }
            catch { /* guard restore must never mask the conversion result */ }
        }

        // aggregate
        int okCount = 0, convertedCount = 0, noopCount = 0, failedCount = 0, rolledBackCount = 0, wouldConvertCount = 0;
        string? firstErrorCode = null;
        var errors = new List<string>();
        foreach (var r in results)
        {
            var t = r.GetType();
            bool ok = (bool)(t.GetProperty("ok")?.GetValue(r) ?? false);
            string status = (string)(t.GetProperty("status")?.GetValue(r) ?? "");
            bool rolledBack = (bool)(t.GetProperty("rolledBack")?.GetValue(r) ?? false);
            if (ok) okCount++; else
            {
                failedCount++;
                if (firstErrorCode == null) firstErrorCode = (string?)t.GetProperty("errorCode")?.GetValue(r);
                string? msg = (string?)t.GetProperty("error")?.GetValue(r);
                if (!string.IsNullOrEmpty(msg)) errors.Add($"{pouNameFromResult(t, r)}: {msg}");
            }
            if (rolledBack) rolledBackCount++;
            if (status == "converted") convertedCount++;
            else if (status == "noop") noopCount++;
            else if (status == "would_convert") wouldConvertCount++;
        }

        object? packed = null;
        if (!dryRun && convertedCount > 0)
        {
            HcppPackSummary? summary = ws.CommitIfNeeded();
            if (summary != null)
                packed = new { path = summary.HcppPath, sizeBytes = summary.FileSize, entryCount = summary.EntryCount, crc32 = "0x" + summary.Crc32.ToString("X8") };
        }

        // dryRun is strictly read-only: no backup directory, no audit file, no file writes at all.
        if (!dryRun) AppendAuditLine(backupRoot, new
        {
            ts = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            action = LadderInplaceAction, dryRun, projectPath, hcpPath = ws.HcpPath, pouNames,
            summary = new { total = pouNames.Count, ok = okCount, converted = convertedCount, noop = noopCount, wouldConvert = wouldConvertCount, failed = failedCount, rolledBack = rolledBackCount },
            errorCode = firstErrorCode
        });

        // Optional hidden-desktop GUI capture of each converted POU (post-conversion, on an isolated
        // temp copy of the project). Capture failures never fail the conversion itself.
        List<object>? visualCaptures = null;
        object? visualVerifyLimit = null;
        if (!dryRun && visualVerify && convertedCount > 0)
        {
            visualCaptures = new List<object>();
            try
            {
                var vTasks = new List<GuiCaptureTask>();
                int convertedForCapture = 0;
                foreach (var r in results)
                {
                    var t = r.GetType();
                    bool rok = (bool)(t.GetProperty("ok")?.GetValue(r) ?? false);
                    string st = (string)(t.GetProperty("status")?.GetValue(r) ?? "");
                    if (!rok || st != "converted") continue;
                    convertedForCapture++;
                    if (vTasks.Count >= 20) continue; // same per-call cap as capture_ladder
                    string name = pouNameFromResult(t, r);
                    vTasks.Add(new GuiCaptureTask
                    {
                        PouName = name,
                        Scroll = visualScroll,
                        OutPng = DefaultCapturePngPath(ws.ProjectName, name),
                        UseDefaultOutPng = true
                    });
                }
                if (convertedForCapture > vTasks.Count)
                {
                    int omitted = convertedForCapture - vTasks.Count;
                    visualVerifyLimit = new
                    {
                        maxShots = 20,
                        requested = convertedForCapture,
                        scheduled = vTasks.Count,
                        omitted,
                        warning = $"visualVerify captures at most 20 converted POUs per call; {omitted} additional converted POU(s) were not captured."
                    };
                }
                if (vTasks.Count > 0)
                {
                    GuiCaptureRunResult guiRun = RunGuiCapture(ws.ProjectDir, Path.GetFileName(ws.HcpPath), vTasks, 1600, 1000, 30, overwrite: false, ws.ProjectName);
                    foreach (var s in guiRun.Shots)
                    {
                        visualCaptures.Add(new
                        {
                            pouName = s.PouName,
                            ok = s.Ok,
                            pngPath = s.PngPath,
                            width = s.Width,
                            height = s.Height,
                            bytes = s.Bytes,
                            scroll = s.Scroll,
                            openedPou = s.OpenedPou,
                            warning = s.Warning,
                            error = s.Error ?? guiRun.FatalError
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                visualCaptures.Add(new { ok = false, error = "E_CAPTURE_EXCEPTION: " + ex.Message });
            }
        }

        bool allOk = failedCount == 0;
        return new
        {
            ok = allOk,
            action = LadderInplaceAction,
            direction,
            dryRun,
            projectPath,
            hcpPath = ws.HcpPath,
            hcppPath = packed,
            visualCaptures,
            visualVerifyLimit,
            environment = new
            {
                autoShopVersion = env.AutoShopVersion,
                elementEntityPath = env.ElementEntityPath,
                elementEntitySha256 = env.ElementEntitySha256,
                elementEntityMatchesVerified = true,
                clistImports = new
                {
                    module = "InterfaceMgr.dll",
                    resolvedBy = "GetProcAddress(decorated export name)",
                    getHeadPosition = ClistHeadPosExportName,
                    getNext = ClistNextExportName,
                    rvas = new[] { "0x" + env.FnHeadPosRva.ToString("X"), "0x" + env.FnNextRva.ToString("X") }
                },
                vtableSource = "CLDData::CreateCorrespondElem(kind, mode) factory templates (runtime-derived, fail-closed on structural self-check)",
                verifiedVtableRvas = new Dictionary<string, string>
                {
                    ["2dBlock"] = "0x" + env.VtBlock2dRva.ToString("X"),
                    ["1dInstruction"] = "0x" + env.VtInst1dRva.ToString("X"),
                    ["compareContact"] = "0x" + env.VtCompareContactRva.ToString("X")
                }
            },
            summary = new
            {
                total = pouNames.Count, ok = okCount, converted = convertedCount, noop = noopCount,
                wouldConvert = wouldConvertCount, failed = failedCount, rolledBack = rolledBackCount
            },
            results,
            errorCode = allOk ? null : firstErrorCode,
            error = allOk ? null : string.Join("; ", errors),
            hint = allOk ? null : LadderHintFor(firstErrorCode)
        };
    }

    private static string pouNameFromResult(Type t, object r)
    {
        return (string)(t.GetProperty("pouName")?.GetValue(r) ?? "?");
    }

    private static string? LadderHintFor(string? code) => code switch
    {
        "E_BASELINE_UNHEALTHY" => "输入工程该 POU 的 EXECUTE/STB 已不健康（代码为空/几何被重置），拒绝在损坏基线上转换。请先换用健康备份；确认坚持转换可传 allowUnhealthyBaseline=true（不推荐）。",
        "E_VERIFY_FAILED" => "保存后回读校验失败，已自动用备份回滚原文件；请把本次返回的 verification 明细与备份目录一并保留用于分析。",
        "E_NATIVE_VERSION_MISMATCH" => "当前 AutoShop/ElementEntity.dll 版本未被验证，禁写。",
        _ => null
    };

    private object ProcessInplacePou(
        ProjectWorkspaceContext ws, XDocument doc, bool isH530, NativeProjectSession session,
        LadderNativeEnv env, string pouName, bool dryRun, bool allowUnhealthyBaseline,
        bool includeElements, string backupRoot, string stamp, string direction)
    {
        object Fail(string code, string message, object? baseline = null, object? plan = null, object? verification = null,
            object? before = null, object? after = null, bool rolledBack = false, object? backup = null, string? hint = null)
        {
            return new
            {
                ok = false, pouName, direction, status = "failed", dryRun, errorCode = code, error = message,
                hint = hint ?? LadderHintFor(code),
                baseline, plan, verification, before, after, rolledBack, backup
            };
        }

        var rec = HcpProjectXml.GetFileRecords(doc).FirstOrDefault(r =>
            string.Equals(r.Caption, pouName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(r.FileName, pouName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Path.GetFileNameWithoutExtension(r.FileName), pouName, StringComparison.OrdinalIgnoreCase));
        if (rec == null)
            return Fail("E_POU_NOT_FOUND", $"POU '{pouName}' 不存在于工程 '{ws.HcpPath}' 中。");
        if (!rec.FileName.EndsWith(".LD", StringComparison.OrdinalIgnoreCase))
            return Fail("E_NOT_LADDER", $"POU '{rec.FileName}' 不是梯形图 (.LD) 文件，in-place 转换只适用于 .LD。");

        string fullPath = Path.Combine(ws.ProjectDir, rec.FileName);
        if (!File.Exists(fullPath))
            return Fail("E_FILE_NOT_FOUND", $"LD 文件不存在：{fullPath}");

        if (IsFileExclusivelyLocked(fullPath))
            return Fail("E_FILE_LOCKED", $"LD 文件当前被其他进程独占占用（可能正被 AutoShop GUI 打开）：{fullPath}",
                hint: "请先关闭占用该工程的 AutoShop 窗口并稍候重试。");

        string beforeFileSha;
        string beforeIl;
        LadderSnapshot beforeSnap;
        LadderConvertPlan plan;
        Ladder2dDonorProbe? donorProbe = null;
        try
        {
            beforeFileSha = Sha256FileHex(fullPath);
            beforeIl = DecompileLdToIl(session, fullPath);
            if (string.IsNullOrEmpty(beforeIl))
                return Fail("E_IL_READ_FAILED", $"无法从 '{rec.FileName}' 反编译出现有 IL，已中止（不写任何文件）。");

            IntPtr pLd = CreateLDData();
            if (!BaseDataOpen(pLd, fullPath))
                return Fail("E_OPEN_FAILED", $"BaseDataOpen 打开失败：{fullPath}");
            beforeSnap = BuildLadderSnapshot(pLd, env, beforeIl, includeElements);
            List<LadderElementRef> elems = EnumerateLadderElements(pLd, env, out _);
            plan = BuildConvertPlan(elems, env, direction);
            if (direction == "1d_to_2d")
            {
                // probe each unique instruction once: fills real 2D heights + donors, moves
                // unconvertible instructions to plan.Skipped instead of failing the whole POU
                donorProbe = new Ladder2dDonorProbe();
                Prepare1dTo2dPlan(plan, env, session, isH530, donorProbe);
            }
        }
        catch (LadderInplaceException ex)
        {
            return Fail(ex.Code, ex.Message, hint: ex.Hint);
        }

        var healthReasons = EvaluateBaselineHealth(beforeSnap);
        bool baselineHealthy = healthReasons.Count == 0;
        object baselineDto = new
        {
            healthy = baselineHealthy,
            reasons = healthReasons,
            elementCount = beforeSnap.ElementCount,
            connectorCount = beforeSnap.ConnectorCount,
            stbCount = beforeSnap.Stbs.Count,
            emptyStbCaptions = beforeSnap.Stbs.Where(s => s.Found && s.CodeLen == 0).Select(s => s.Caption).ToList(),
            missingStbCaptions = beforeSnap.Stbs.Where(s => !s.Found).Select(s => s.Caption).ToList(),
            twoDBlocks = beforeSnap.TwoDBlocks,
            compareContacts = beforeSnap.CompareContacts,
            vtCounts = beforeSnap.VtCounts
        };
        object planDto = new
        {
            direction,
            convertibleTotal = plan.Items.Count,
            instructionBlocks = plan.InstructionBlockCount,
            compareContacts = plan.CompareContactCount,
            skippedTotal = plan.Skipped.Count,
            items = plan.Items.Select(i => new { conn = i.Conn, elem = i.Elem, kind = i.Kind, oldVtRva = i.OldVtRva, text = i.Text, targetWidth = i.TargetWidth, targetHeight = i.TargetHeight }).ToList(),
            skipped = plan.Skipped.Select(s => new { conn = s.Conn, elem = s.Elem, kind = s.Kind, text = s.Text, reasonCode = s.ReasonCode, reason = s.Reason }).ToList()
        };
        object beforeDto = SnapshotToDto(beforeSnap, includeElements);

        if (!baselineHealthy && !allowUnhealthyBaseline)
        {
            return Fail("E_BASELINE_UNHEALTHY",
                $"基线不健康，拒绝转换：{string.Join("；", healthReasons)}。未写入任何文件。",
                baseline: baselineDto, plan: planDto, before: beforeDto);
        }

        if (plan.Items.Count == 0)
        {
            return new
            {
                ok = true, pouName = rec.Caption, direction, fileName = rec.FileName, ldPath = fullPath, status = "noop", dryRun,
                baseline = baselineDto, plan = planDto, before = beforeDto,
                changed = false, saved = false, reopened = false, rolledBack = false
            };
        }

        if (dryRun)
        {
            return new
            {
                ok = true, pouName = rec.Caption, direction, fileName = rec.FileName, ldPath = fullPath, status = "would_convert", dryRun,
                baseline = baselineDto, plan = planDto, before = beforeDto,
                changed = false, saved = false, reopened = false, rolledBack = false
            };
        }

        // ---- backup before any write
        string backupDir, backupFile, backupSha;
        try
        {
            (backupDir, backupFile, backupSha) = CreateTimestampedBackup(fullPath, backupRoot, stamp, rec.Caption, env.AutoShopVersion, env.ElementEntitySha256);
            if (!backupSha.Equals(beforeFileSha, StringComparison.OrdinalIgnoreCase))
                return Fail("E_BACKUP_FAILED", "备份文件哈希与原始文件不一致，已中止，未写入工程文件。");
        }
        catch (Exception ex)
        {
            return Fail("E_BACKUP_FAILED", $"创建时间戳备份失败，未写入工程文件：{ex.Message}");
        }
        object backupDto = new { dir = backupDir, file = backupFile, sha256 = backupSha };

        // ---- apply native in-place conversion on the already opened LD object
        IntPtr pMut = CreateLDData();
        if (!BaseDataOpen(pMut, fullPath))
            return Fail("E_OPEN_FAILED", $"BaseDataOpen 打开失败：{fullPath}", baseline: baselineDto, plan: planDto, before: beforeDto, backup: backupDto);

        List<LadderElementRef> mutElems = EnumerateLadderElements(pMut, env, out _);
        LadderConvertPlan mutPlan = BuildConvertPlan(mutElems, env, direction);
        if (direction == "1d_to_2d" && donorProbe != null)
            Prepare1dTo2dPlan(mutPlan, env, session, isH530, donorProbe);
        var convertedDetails = new List<object>();
        try
        {
            ApplyConvertPlan(pMut, env, mutPlan, convertedDetails, session, isH530, donorProbe);
        }
        catch (LadderInplaceException ex)
        {
            return Fail(ex.Code, ex.Message, baseline: baselineDto, plan: planDto, before: beforeDto, backup: backupDto, hint: ex.Hint);
        }

        bool saved = BaseDataSave(pMut, fullPath);
        if (!saved)
        {
            bool restored = TryRollback(fullPath, backupFile, backupDir, beforeFileSha, out string rbDetail);
            return Fail("E_SAVE_FAILED", $"BaseDataSave 保存失败：{fullPath}；回滚{(restored ? "成功" : "失败：" + rbDetail)}",
                baseline: baselineDto, plan: planDto, before: beforeDto, backup: backupDto, rolledBack: restored);
        }

        // ---- reopen + verify
        LadderSnapshot afterSnap;
        string afterIl;
        try
        {
            afterIl = DecompileLdToIl(session, fullPath);
            IntPtr pAfter = CreateLDData();
            bool reopenedOk = BaseDataOpen(pAfter, fullPath);
            if (!reopenedOk || string.IsNullOrEmpty(afterIl))
            {
                bool restored = TryRollback(fullPath, backupFile, backupDir, beforeFileSha, out string rbDetail);
                return Fail("E_REOPEN_FAILED", $"保存后重开/反编译失败（open={reopenedOk}, ilLen={(afterIl ?? "").Length}）：{fullPath}；回滚{(restored ? "成功" : "失败：" + rbDetail)}",
                    baseline: baselineDto, plan: planDto, before: beforeDto, backup: backupDto, rolledBack: restored);
            }
            afterSnap = BuildLadderSnapshot(pAfter, env, afterIl, includeElements);
        }
        catch (Exception ex)
        {
            bool restored = TryRollback(fullPath, backupFile, backupDir, beforeFileSha, out string rbDetail);
            return Fail("E_REOPEN_FAILED", $"保存后重开校验异常：{ex.Message}；回滚{(restored ? "成功" : "失败：" + rbDetail)}",
                baseline: baselineDto, plan: planDto, before: beforeDto, backup: backupDto, rolledBack: restored);
        }

        // ---- verification matrix
        var checks = new List<(string name, bool pass, string detail)>();
        string normBefore = NormalizeLineEndings(beforeIl);
        string normAfter = NormalizeLineEndings(afterIl);
        checks.Add(("ilEqual", normBefore == normAfter, $"len {normBefore.Length} -> {normAfter.Length}"));
        checks.Add(("connectorCountEqual", beforeSnap.ConnectorCount == afterSnap.ConnectorCount, $"{beforeSnap.ConnectorCount} -> {afterSnap.ConnectorCount}"));
        checks.Add(("elementCountEqual", beforeSnap.ElementCount == afterSnap.ElementCount, $"{beforeSnap.ElementCount} -> {afterSnap.ElementCount}"));

        // STB signature equality (caption, vtable/type, x/y/width/height, display floats, code sha256)
        bool stbsEqual = beforeSnap.Stbs.Count == afterSnap.Stbs.Count;
        var stbDiff = new List<string>();
        var stbMoved = new List<string>();
        if (stbsEqual)
        {
            for (int i = 0; i < beforeSnap.Stbs.Count; i++)
            {
                var b = beforeSnap.Stbs[i];
                var a = afterSnap.Stbs.FirstOrDefault(x => x.Caption == b.Caption);
                if (a == null) { stbsEqual = false; stbDiff.Add($"{b.Caption}: missing after"); continue; }
                if (direction == "1d_to_2d")
                {
                    // 1D -> 2D grows rows into native 2D block height, so AutoShop's own save re-lays out
                    // the horizontal position of neighbouring EXECUTE/STB boxes. Geometry may move but the
                    // STB data (caption, vtable/type, size, display floats, code) must stay identical.
                    if (b.DataSignature != a.DataSignature) { stbsEqual = false; stbDiff.Add($"{b.Caption}: before[{b.DataSignature}] != after[{a.DataSignature}]"); }
                    else if (b.Signature != a.Signature) stbMoved.Add($"{b.Caption}: ({b.PosX},{b.PosY}) -> ({a.PosX},{a.PosY})");
                }
                else if (b.Signature != a.Signature) { stbsEqual = false; stbDiff.Add($"{b.Caption}: before[{b.Signature}] != after[{a.Signature}]"); }
            }
        }
        else
        {
            stbDiff.Add($"stb count {beforeSnap.Stbs.Count} -> {afterSnap.Stbs.Count}");
        }
        checks.Add(("stbsEqual", stbsEqual, stbDiff.Count == 0
            ? $"{beforeSnap.Stbs.Count} STB identical" + (stbMoved.Count > 0 ? " (native layout moved: " + string.Join("; ", stbMoved) + ")" : "")
            : string.Join("; ", stbDiff)));

        bool stbsNonEmptyAfter = afterSnap.Stbs.All(s => s.Found && s.CodeLen > 0) || afterSnap.Stbs.Count == 0;
        checks.Add(("stbsNonEmpty", stbsNonEmptyAfter, $"{afterSnap.Stbs.Count(s => s.CodeLen == 0)} empty"));
        string instVt = "0x" + env.VtInst1dRva.ToString("X");
        string cmpVt = "0x" + env.VtCompareContactRva.ToString("X");
        string blockVt = "0x" + env.VtBlock2dRva.ToString("X");
        int instBefore = beforeSnap.VtCounts.TryGetValue(instVt, out int ib) ? ib : 0;
        int cmpBefore = beforeSnap.VtCounts.TryGetValue(cmpVt, out int cb) ? cb : 0;
        int actualInstAfter = afterSnap.VtCounts.TryGetValue(instVt, out int ia) ? ia : 0;
        int actualCmpAfter = afterSnap.VtCounts.TryGetValue(cmpVt, out int ca) ? ca : 0;
        int expectedTwoDAfter = beforeSnap.TwoDBlocks;
        if (direction == "2d_to_1d")
        {
            checks.Add(("twoDResidualZero", afterSnap.TwoDBlocks == 0, $"{beforeSnap.TwoDBlocks} -> {afterSnap.TwoDBlocks}"));
            bool noOverlapRegression = afterSnap.OverlapCount <= beforeSnap.OverlapCount;
            checks.Add(("rectOverlapNotWorse", noOverlapRegression, $"{beforeSnap.OverlapCount} -> {afterSnap.OverlapCount}"));

            // expected converted counts: each planned item must now live in its target template
            int expectInstAfter = instBefore + plan.InstructionBlockCount;
            int expectCmpAfter = cmpBefore + plan.CompareContactCount;
            checks.Add(("instructionTemplateCount", actualInstAfter == expectInstAfter, $"{actualInstAfter} (expected {expectInstAfter})"));
            checks.Add(("compareTemplateCount", actualCmpAfter == expectCmpAfter, $"{actualCmpAfter} (expected {expectCmpAfter})"));

            // Converted elements must reopen with native 1D geometry (height 2, width from the native
            // operand-cell rule capped at the block's own footprint), not the 2D block size they replaced.
            // Connector indices can be renumbered on save, so match by instruction text instead of conn/elem.
            var geomBad = new List<string>();
            foreach (var grp in plan.Items.GroupBy(i => (Text: i.Text ?? "", i.TargetWidth, i.TargetHeight)))
            {
                int need = grp.Count();
                int tw = grp.Key.TargetWidth;
                int th = grp.Key.TargetHeight;
                int got = afterSnap.ElementGeom.Count(x =>
                    x.Text == grp.Key.Text && (x.Vt == instVt || x.Vt == cmpVt) && x.W == tw && x.H == th);
                if (got < need)
                    geomBad.Add($"'{ShortPreview(grp.Key.Text, 24)}' {got}/{need} (want {tw}x{th})");
            }
            foreach (var x in afterSnap.ElementGeom.Where(x => (x.Vt == instVt || x.Vt == cmpVt) && x.H != Ladder1dHeight))
                geomBad.Add($"{x.Vt} {x.W}x{x.H} '{ShortPreview(x.Text, 24)}'");
            checks.Add(("convertedGeometry1d", geomBad.Count == 0,
                geomBad.Count == 0 ? $"{plan.Items.Count} converted element(s) at native 1D geometry" : string.Join("; ", geomBad)));
        }
        else
        {
            // 1D -> 2D: each planned element must now be a native 2D block, 1D template counts must drop
            // accordingly, and the new blocks must reopen with real 2D geometry (height >= 4 rows).
            expectedTwoDAfter = beforeSnap.TwoDBlocks + plan.Items.Count;
            checks.Add(("twoDBlocksExpected", afterSnap.TwoDBlocks == expectedTwoDAfter,
                $"{beforeSnap.TwoDBlocks} -> {afterSnap.TwoDBlocks} (expected {expectedTwoDAfter})"));
            int expectInstAfter = instBefore - plan.InstructionBlockCount;
            int expectCmpAfter = cmpBefore - plan.CompareContactCount;
            checks.Add(("instruction1dCountDecreased", actualInstAfter == expectInstAfter, $"{actualInstAfter} (expected {expectInstAfter})"));
            checks.Add(("compare1dCountDecreased", actualCmpAfter == expectCmpAfter, $"{actualCmpAfter} (expected {expectCmpAfter})"));
            var geomBad = new List<string>();
            foreach (var grp in plan.Items.GroupBy(i => (i.Kind, i.Text ?? "")))
            {
                int need = grp.Count();
                int wantType = grp.Key.Kind == "compareContact" ? LadderCompareContactElementType : LadderInstElementType;
                int had = beforeSnap.ElementGeom.Count(x => x.Vt == blockVt && x.Type == wantType && x.Text == grp.Key.Item2);
                int got = afterSnap.ElementGeom.Count(x => x.Vt == blockVt && x.Type == wantType && x.Text == grp.Key.Item2 && x.W >= 2 && x.H >= 4);
                if (got < had + need)
                    geomBad.Add($"'{ShortPreview(grp.Key.Item2, 24)}' {got}/{had + need} (2D type {wantType}, h>=4)");
            }
            checks.Add(("convertedGeometry2d", geomBad.Count == 0,
                geomBad.Count == 0 ? $"{plan.Items.Count} converted element(s) at native 2D geometry" : string.Join("; ", geomBad)));
        }

        bool verifyOk = checks.All(c => c.pass);
        // Test-only fault injection: proves the post-save verification rollback path end to end.
        if (Environment.GetEnvironmentVariable("INOVANCE_MCP_FAULT") == "verify_fail")
        {
            checks.Add(("faultInjectedVerifyFail", false, "INOVANCE_MCP_FAULT=verify_fail"));
            verifyOk = false;
        }
        string afterFileSha = Sha256FileHex(fullPath);
        object verificationDto = new
        {
            passed = verifyOk,
            direction,
            ilEqual = checks[0].pass,
            stbsEqual,
            stbsNonEmptyAfter,
            stbPositionsMoved = stbMoved,
            twoDResidualAfter = afterSnap.TwoDBlocks,
            twoDBlocksBefore = beforeSnap.TwoDBlocks,
            twoDBlocksAfter = afterSnap.TwoDBlocks,
            twoDBlocksExpected = expectedTwoDAfter,
            compareContactCountAfter = actualCmpAfter,
            instructionCountAfter = actualInstAfter,
            rectOverlapPairsBefore = beforeSnap.OverlapCount,
            rectOverlapPairsAfter = afterSnap.OverlapCount,
            checks = checks.Select(c => new { name = c.name, pass = c.pass, detail = c.detail }).ToList()
        };
        object afterDto = SnapshotToDto(afterSnap, includeElements);

        if (!verifyOk)
        {
            bool restored = TryRollback(fullPath, backupFile, backupDir, beforeFileSha, out string rbDetail);
            return Fail("E_VERIFY_FAILED",
                $"保存后回读校验未通过（{string.Join(", ", checks.Where(c => !c.pass).Select(c => c.name))}）；已回滚备份文件：{rbDetail}",
                baseline: baselineDto, plan: planDto, before: beforeDto, after: afterDto,
                verification: verificationDto, rolledBack: restored, backup: backupDto);
        }

        return new
        {
            ok = true,
            pouName = rec.Caption,
            direction,
            fileName = rec.FileName,
            ldPath = fullPath,
            status = "converted",
            dryRun = false,
            baseline = baselineDto,
            plan = planDto,
            applied = new
            {
                instructionBlocks = plan.InstructionBlockCount,
                compareContacts = plan.CompareContactCount,
                elements = convertedDetails
            },
            before = beforeDto,
            after = afterDto,
            verification = verificationDto,
            changed = !afterFileSha.Equals(beforeFileSha, StringComparison.OrdinalIgnoreCase),
            fileSha256Before = beforeFileSha,
            fileSha256After = afterFileSha,
            saved = true,
            reopened = true,
            rolledBack = false,
            backup = backupDto
        };
    }

    private static bool TryRollback(string ldPath, string backupFile, string backupDir, string expectedBeforeSha, out string detail)
    {
        try
        {
            // keep the failed output for diagnosis, then restore the byte-identical backup
            try
            {
                string failedDir = Path.Combine(backupDir, "failed_attempt");
                Directory.CreateDirectory(failedDir);
                File.Copy(ldPath, Path.Combine(failedDir, Path.GetFileName(ldPath)), overwrite: true);
            }
            catch { }
            File.Copy(backupFile, ldPath, overwrite: true);
            string restoredSha = Sha256FileHex(ldPath);
            bool ok = restoredSha.Equals(expectedBeforeSha, StringComparison.OrdinalIgnoreCase);
            detail = ok ? $"restored {ldPath} sha256={restoredSha}" : $"hash mismatch after restore: {restoredSha}";
            return ok;
        }
        catch (Exception ex)
        {
            detail = ex.Message;
            return false;
        }
    }
}
