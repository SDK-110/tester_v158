using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Festool.Sdk.ApplicationLayer.FmpProtobuf;
using Festool.Sdk.ApplicationLayer.FmpProtobuf.Scheme;
using MiniExcelLibs;

namespace testapp
{
    /// <summary>
    /// ETS EVO 主电子 EOL 功能测试（DRW 11414862A）
    /// 依据：11414862A_EVO_test_specification.pdf 第 5.2 节 Test sequence、第 6 章 Table 1。
    ///
    /// 范围：仅实现文档中标注 "Call function" 的步骤（FMPv2 / Protobuf 调用）。
    ///       纯硬件动作（接线、供电、短路电流测量、拨动开关、放电、贴标）由治具或测试序列的其它函数完成。
    ///
    /// 参数约定（与 testcase_dll.pointfun 一致）：
    ///   a = 期望值 / 范围下限；b = 范围上限；c(out) = 实测值或错误描述；d = Trace 配置函数用作 xlsx 路径，其它步骤预留；返回 "pass" / "fail"。
    ///   a / b 传空串时采用 PDF 规定的默认值。
    ///
    /// 集成方式（在 testcase_dll 构造函数"注册 case 函数"区调用一次）：
    ///   new FEST_EVO_test(festoolcom).Register(this);   // Register 接收 testcase_dll，注册到 tc.funcs
    /// </summary>
    class FEST_EVO_test
    {
        // PDF 步骤 16 / 20 给出的解锁密钥（与 FestoolCom.cs 中 MMU 产品的密钥不同，勿混用）
        private const uint TEST_MODE_KEY = 1546973265;   // step16 SetDeviceModeAsync(MODE_TEST, ...)
        private const uint PDAT_MODE_KEY = 2546279413;   // step20 SetDeviceModeAsync(MODE_PDAT, ...)

        // Trace 配置文件（放在程序运行目录，随 exe 分发）
        private const string TRACE_CONFIG_FILE = "FEST_EVO_trace_config.xlsx";
        private const string TRACE_SHEET = "TraceConfig";

        private readonly FestoolCom _com;
        private TraceData _trace;                        // step18 保存，step21/22/78 使用

        public FEST_EVO_test(FestoolCom com)
        {
            if (com == null || com._fmpProtobuf == null)
                throw new ArgumentNullException(nameof(com), "FestoolCom 未完成初始化");
            _com = com;
        }

        // =====================================================================
        // 注册函数：接收 testcase_dll，把 PDF 每个 "Call function" 步骤登记到 tc.funcs
        // =====================================================================
        public void Register(testcase_dll tc)
        {
            if (tc == null) throw new ArgumentNullException(nameof(tc));
            var m = tc.funcs;

            // ---- Trace data 配置 / 读取（配置项目来自 FEST_EVO_trace_config.xlsx）----
            m.Add("EVO_TRACE_CONFIG", TraceConfig);      // 读 xlsx → 配置 TraceData → 写 DUT → 读回校验
            m.Add("EVO_TRACE_READ", TraceRead);          // 读 DUT 的 TraceData 并按 Table 1 输出全部字段

            // ---- 模式 / Trace（step 16~22）----
            m.Add("EVO_16_EnterTestMode", EnterTestMode);   // SetDeviceModeAsync(MODE_TEST, 1546973265)
            m.Add("EVO_17_ResetEeprom", ResetEeprom);       // SetTmCommandAsync(KEY_RESET_EEPROM)
            m.Add("EVO_18_ReadTraceData", ReadTraceData);   // ReadTraceDataAsync() 保存对象
            m.Add("EVO_19_SetTraceSerial", SetTraceSerial); // 数据准备(step19，无 Call function)：写入序列号
            m.Add("EVO_20_UnlockPdat", UnlockPdat);         // SetDeviceModeAsync(MODE_PDAT, 2546279413)
            m.Add("EVO_21_WriteTraceData", WriteTraceData); // WriteTraceDataAsync(saved)
            m.Add("EVO_22_ValidateTrace", ValidateTrace);   // ReadTraceDataAsync() 与保存对象比对

            // ---- 基础功能（step 23~29）----
            m.Add("EVO_23_VdcLink", VdcLink);               // KEY_DC_LINK_VOLTAGE_MV      60000 ±10%
            m.Add("EVO_24_Supply15V", Supply15V);           // KEY_SUPPLY_VOLTAGE_15V_MV   16000 ±5%
            m.Add("EVO_25_GridFrequency", GridFrequency);   // KEY_GRID_FREQUENCY_HZ        tbd，仅上报
            m.Add("EVO_26_SpeedPoti", SpeedPoti);           // KEY_SPEED_POTENTIOMETER_MV   tbd，仅上报
            m.Add("EVO_27_AccSensor", AccSensor);           // KEY_TEST_READ_ACC_SENSOR     9810 ±5%
            m.Add("EVO_28_PaddleSensor", PaddleSensor);     // KEY_TRIGGER_SWITCH_MV        tbd，仅上报(IC8)
            m.Add("EVO_29_TempIgbt", TempIgbt);             // KEY_ELECTRONIC_TEMP_100MC    200 < v < 300

            // ---- 灯 / Flash（step 30~34）----
            m.Add("EVO_30_LightOn", LightOn);               // SetTmCommandAsync(KEY_SET_LIGHT_ON, true)
            m.Add("EVO_32_LightOff", LightOff);             // SetTmCommandAsync(KEY_SET_LIGHT_ON, false)
            m.Add("EVO_34_FlashTest", FlashTest);           // KEY_TEST_EXTERNAL_FLASH      true

            // ---- 开关状态（step 36~46）----
            m.Add("EVO_36_TriggerSwOn", TriggerSwOn);       // KEY_TRIGGER_SWITCH_ON   true
            m.Add("EVO_38_TriggerSwOff", TriggerSwOff);     // KEY_TRIGGER_SWITCH_ON   false
            m.Add("EVO_40_PowerSwOn", PowerSwOn);           // KEY_POWER_SWITCH_ON     true
            m.Add("EVO_42_PowerSwOff", PowerSwOff);         // KEY_POWER_SWITCH_ON     false
            m.Add("EVO_44_LightSwOn", LightSwOn);           // KEY_LIGHT_SWITCH_ON     true
            m.Add("EVO_46_LightSwOff", LightSwOff);         // KEY_LIGHT_SWITCH_ON     false

            // ---- 相电流偏置（step 47~48）----
            m.Add("EVO_47_OffsetPhaseV", OffsetPhaseV);     // KEY_OFFSET_PHASE_V_MV  -150 < v < 150
            m.Add("EVO_48_OffsetPhaseW", OffsetPhaseW);     // KEY_OFFSET_PHASE_W_MV  -150 < v < 150

            // ---- 功率级 / PWM（step 49~74）----
            m.Add("EVO_49_ReduceOcpOff", ReduceOcpOff);     // KEY_REDUCE_OVERCURRENT_LIMIT_ON, false
            m.Add("EVO_50_PwmOff", PwmOff);                 // KEY_SET_PWM_U_V_W_OFF
            m.Add("EVO_51_PwmUvOn", PwmUvOn);               // KEY_SET_PWM_PHASE_U_VLOW
            m.Add("EVO_52_CurrentV", CurrentV);             // KEY_CURRENT_PHASE_V_MA  -11500 < v < -8500
            m.Add("EVO_53_FaultFalse", FaultFalse);         // KEY_POWERSTAGE_FAULT    false
            m.Add("EVO_54_PwmOff", PwmOff);
            m.Add("EVO_55_ReduceOcpOn", ReduceOcpOn);       // KEY_REDUCE_OVERCURRENT_LIMIT_ON, true
            m.Add("EVO_56_PwmUvOn", PwmUvOn);
            m.Add("EVO_57_FaultTrue", FaultTrue);           // KEY_POWERSTAGE_FAULT    true
            m.Add("EVO_58_PwmOff", PwmOff);
            m.Add("EVO_59_ReduceOcpOff", ReduceOcpOff);
            m.Add("EVO_60_PwmOff", PwmOff);
            m.Add("EVO_61_PwmVwOn", PwmVwOn);               // KEY_SET_PWM_PHASE_V_WLOW
            m.Add("EVO_62_CurrentW", CurrentW);             // KEY_CURRENT_PHASE_W_MA  -11500 < v < -8500
            m.Add("EVO_63_FaultFalse", FaultFalse);
            m.Add("EVO_64_PwmOff", PwmOff);
            m.Add("EVO_65_ReduceOcpOn", ReduceOcpOn);
            m.Add("EVO_66_PwmVwOn", PwmVwOn);
            m.Add("EVO_67_FaultTrue", FaultTrue);
            m.Add("EVO_68_PwmOff", PwmOff);
            m.Add("EVO_69_ReduceOcpOff", ReduceOcpOff);
            m.Add("EVO_70_PwmOff", PwmOff);
            m.Add("EVO_71_PwmWvOn", PwmWvOn);               // KEY_SET_PWM_PHASE_W_VLOW
            m.Add("EVO_72_CurrentV", CurrentV);             // PDF 写 current V（W-V ON 后，疑为 W，见方法注释）
            m.Add("EVO_73_FaultFalse", FaultFalse);
            m.Add("EVO_74_PwmOff", PwmOff);

            // ---- RFID 复核（step 78）----
            m.Add("EVO_78_RfidTraceCheck", RfidTraceCheck); // ReadTraceDataAsync() 与保存对象比对
        }

        // =====================================================================
        // 底层调用封装：统一超时、返回码与异常，减少各步骤重复代码
        // =====================================================================

        private static string R(bool ok) => ok ? "pass" : "fail";

        private static void Log(string s)
        {
            try { mylib.utility_func.callbackdebuginfo(s); } catch { /* 日志不可用时忽略 */ }
        }

        private static int ParamInt(string s, int fallback) => int.TryParse(s, out var v) ? v : fallback;

        private static bool ParamBool(string s, bool fallback) => bool.TryParse(s, out var v) ? v : fallback;

        private static uint UnixSeconds(DateTime t) =>
            (uint)(t.ToUniversalTime() - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;

        private bool TryReadInt(TmValue.Types.Key key, out int value, out string c, int timeout = 2000)
        {
            value = 0; c = "";
            try
            {
                var r = _com._fmpProtobuf.V2.ReadTmValueAsync(key, timeout: timeout).Result;
                if (r.ReturnCode != ReturnCode.NoError) { c = "READ_ERROR:" + r.ReturnCode; return false; }
                value = r.Payload.IntValue.Value;
                c = value.ToString();
                return true;
            }
            catch (Exception ex) { Log(ex.ToString()); c = "EXCEPTION:" + ex.Message; return false; }
        }

        private bool TryReadBool(TmValue.Types.Key key, out bool value, out string c, int timeout = 2000)
        {
            value = false; c = "";
            try
            {
                var r = _com._fmpProtobuf.V2.ReadTmValueAsync(key, timeout: timeout).Result;
                if (r.ReturnCode != ReturnCode.NoError) { c = "READ_ERROR:" + r.ReturnCode; return false; }
                value = r.Payload.BoolValue.Value;
                c = value ? "true" : "false";
                return true;
            }
            catch (Exception ex) { Log(ex.ToString()); c = "EXCEPTION:" + ex.Message; return false; }
        }

        private bool TryCommand(TmCommand.Types.Key key, out string c, BoolValue boolParam = null, int timeout = 2000)
        {
            c = "";
            try
            {
                var r = _com._fmpProtobuf.V2.SetTmCommandAsync(key, boolParam: boolParam, timeout: timeout).Result;
                if (r.ReturnCode != ReturnCode.NoError) { c = "CMD_ERROR:" + r.ReturnCode; return false; }
                c = "NOERROR";
                return true;
            }
            catch (Exception ex) { Log(ex.ToString()); c = "EXCEPTION:" + ex.Message; return false; }
        }

        private bool TryMode(DeviceMode.Types.Mode mode, uint unlockKey, out string c, int timeout = 2000)
        {
            c = "";
            try
            {
                var r = _com._fmpProtobuf.V2.SetDeviceModeAsync(mode, unlockKey, timeout: timeout).Result;
                if (r.ReturnCode != ReturnCode.NoError) { c = "MODE_ERROR:" + r.ReturnCode; return false; }
                c = "NOERROR";
                return true;
            }
            catch (Exception ex) { Log(ex.ToString()); c = "EXCEPTION:" + ex.Message; return false; }
        }

        private string CheckIntRange(TmValue.Types.Key key, int lo, int hi, out string c, int timeout = 2000)
        {
            bool ok = TryReadInt(key, out int v, out c, timeout);
            return R(ok && v >= lo && v <= hi);
        }

        private string CheckIntTolerance(TmValue.Types.Key key, int nominal, double pct, string a, string b, out string c)
        {
            int lo = ParamInt(a, (int)Math.Floor(nominal * (1 - pct)));
            int hi = ParamInt(b, (int)Math.Ceiling(nominal * (1 + pct)));
            return CheckIntRange(key, lo, hi, out c);
        }

        private string CheckBool(TmValue.Types.Key key, bool expected, out string c, int timeout = 2000)
        {
            bool ok = TryReadBool(key, out bool v, out c, timeout);
            return R(ok && v == expected);
        }

        // =====================================================================
        // Trace data 配置 / 读取（配置项目来自 FEST_EVO_trace_config.xlsx）
        // 参考 FestoolCom.read_trace_dataAsync（读→配置→解锁→写→读回校验）与 readPdat_forend
        // =====================================================================

        /// <summary>配置行：对应 xlsx 的 Field / Value / Remark 三列。</summary>
        private class TraceConfigRow
        {
            public string Field { get; set; }
            public string Value { get; set; }
            public string Remark { get; set; }
        }

        /// <summary>解析配置文件路径：d 参数优先，否则取程序运行目录下的默认文件。</summary>
        private static string ResolveConfigPath(string d)
        {
            if (!string.IsNullOrWhiteSpace(d) && File.Exists(d)) return d;
            string appDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, TRACE_CONFIG_FILE);
            return File.Exists(appDir) ? appDir : TRACE_CONFIG_FILE;
        }

        /// <summary>读取 xlsx 的 TraceConfig 工作表 → Field/Value 字典。</summary>
        private static Dictionary<string, string> LoadTraceConfig(string path, out string c)
        {
            c = "";
            var cfg = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!File.Exists(path)) { c = "CONFIG_NOT_FOUND:" + path; return cfg; }
                foreach (var row in MiniExcel.Query<TraceConfigRow>(path, sheetName: TRACE_SHEET))
                {
                    if (!string.IsNullOrWhiteSpace(row.Field))
                        cfg[row.Field.Trim()] = (row.Value ?? "").Trim();
                }
                if (cfg.Count == 0) c = "CONFIG_EMPTY:" + path;
                return cfg;
            }
            catch (Exception ex) { Log(ex.ToString()); c = "CONFIG_ERROR:" + ex.Message; return cfg; }
        }

        /// <summary>版本号：字母(A=1,B=2..AA=27)或十进制数字 → uint。</summary>
        private static uint VersionToUInt(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return 0;
            s = s.Trim();
            if (uint.TryParse(s, out var n)) return n;
            uint v = 0;
            foreach (char ch in s.ToUpperInvariant())
                if (ch >= 'A' && ch <= 'Z') v = v * 26 + (uint)(ch - 'A' + 1);
            return v;
        }

        /// <summary>供应商号：4 字节 ASCII，不足补 '\0'（little endian，与 MMU 一致）。</summary>
        private static uint ManufacturerToUInt(string s)
        {
            var bytes = new byte[4];
            if (!string.IsNullOrEmpty(s))
            {
                var src = System.Text.Encoding.ASCII.GetBytes(s);
                Array.Copy(src, bytes, Math.Min(src.Length, 4));
            }
            return BitConverter.ToUInt32(bytes, 0);
        }

        /// <summary>
        /// Trace 配置函数：读 xlsx → 配置 TraceData（未列字段保留设备默认）→ PDAT 解锁 → 写 DUT → 读回校验。
        /// d = xlsx 完整路径（可选）；a = 覆盖序列号（可选）。
        /// </summary>
        string TraceConfig(string a, string b, out string c, string d = "")
        {
            c = "";
            string cfgPath = ResolveConfigPath(d);
            var cfg = LoadTraceConfig(cfgPath, out string cfgErr);
            if (cfg.Count == 0) { c = cfgErr; return "fail"; }

            // 1) 读设备当前 TraceData，未列字段保留默认值
            TraceData td;
            try
            {
                var r = _com._fmpProtobuf.V2.ReadTraceDataAsync().Result;
                if (r.ReturnCode != ReturnCode.NoError || r.Payload.Subproducts.Count == 0)
                { c = "READ_ERROR:" + r.ReturnCode; return "fail"; }
                td = r.Payload;
            }
            catch (Exception ex) { Log(ex.ToString()); c = "EXCEPTION:" + ex.Message; return "fail"; }

            var sp = td.Subproducts[0];
            Func<string, uint> get = key => uint.TryParse(cfg.TryGetValue(key, out var v) ? v : "", out var n) ? n : 0U;

            // 2) 按 Table 1 写入配置字段
            sp.PartNumber             = get("PartNumber");
            sp.Version                = VersionToUInt(cfg.TryGetValue("Version", out var vs) ? vs : "");
            sp.BarePcbPartNumber      = get("BarePcbPartNumber");
            sp.BarePcbVersion         = VersionToUInt(cfg.TryGetValue("BarePcbVersion", out var bv) ? bv : "");
            sp.AssembledPcbPartNumber = get("AssembledPcbPartNumber");
            sp.AssembledPcbVersion    = VersionToUInt(cfg.TryGetValue("AssembledPcbVersion", out var av) ? av : "");
            sp.SchematicPartNumber    = get("SchematicPartNumber");
            sp.SchematicPcbVersion    = VersionToUInt(cfg.TryGetValue("SchematicVersion", out var sv) ? sv : "");
            sp.ManufacturerNumber     = ManufacturerToUInt(cfg.TryGetValue("ManufacturerNumber", out var mf) ? mf : "");

            // 3) 序列号：参数 a > 配置 SerialNumber > 扫描 SN > 时间戳
            ulong serial;
            string serialCfg = cfg.TryGetValue("SerialNumber", out var sc) ? sc : "";
            if (!string.IsNullOrWhiteSpace(a) && ulong.TryParse(a.Trim(), out var sa)) serial = sa;
            else if (!string.IsNullOrWhiteSpace(serialCfg) && ulong.TryParse(serialCfg, out var scc)) serial = scc;
            else if (_com.sn_by_scaner > 0) serial = _com.sn_by_scaner;
            else serial = UnixSeconds(DateTime.Now);
            sp.SerialNumber = serial;

            // 4) 生产日期 / PCBA 生产日期 = 当前 Unix 时间戳
            uint now = UnixSeconds(DateTime.Now);
            sp.ManufacturingDate = now;
            sp.AssembledPcbManufacturingDate = now;

            // 5) PDAT 解锁 → 写 TraceData
            if (!TryMode(DeviceMode.Types.Mode.Pdat, PDAT_MODE_KEY, out c)) return "fail";
            try
            {
                var w = _com._fmpProtobuf.V2.WriteTraceDataAsync(td).Result;
                if (w.ReturnCode != ReturnCode.NoError) { c = "WRITE_ERROR:" + w.ReturnCode; return "fail"; }
            }
            catch (Exception ex) { Log(ex.ToString()); c = "EXCEPTION:" + ex.Message; return "fail"; }

            // 6) 读回校验（逐字段比对 Table 1 字段）
            bool ok = CompareTraceWith(td, out c);
            _trace = td;   // 供后续 step21/22/78 使用
            return R(ok);
        }

        /// <summary>
        /// Trace 读取函数：读 DUT 的 TraceData，按 Table 1 输出全部字段（c = "[字段:值&...]&校验:..."）。
        /// d = xlsx 路径（可选，用于同配置比对）；a 可传期望料号。
        /// </summary>
        string TraceRead(string a, string b, out string c, string d = "")
        {
            c = "";
            TraceData td;
            try
            {
                var r = _com._fmpProtobuf.V2.ReadTraceDataAsync().Result;
                if (r.ReturnCode != ReturnCode.NoError || r.Payload.Subproducts.Count == 0)
                { c = "READ_ERROR:" + r.ReturnCode; return "fail"; }
                td = r.Payload;
            }
            catch (Exception ex) { Log(ex.ToString()); c = "EXCEPTION:" + ex.Message; return "fail"; }

            var sp = td.Subproducts[0];
            string mfn = System.Text.Encoding.ASCII.GetString(BitConverter.GetBytes(sp.ManufacturerNumber)).TrimEnd('\0');

            string val = "["
                + "PartNumber:" + sp.PartNumber + "&"
                + "Version:" + sp.Version + "&"
                + "BarePcbPartNumber:" + sp.BarePcbPartNumber + "&"
                + "BarePcbVersion:" + sp.BarePcbVersion + "&"
                + "AssembledPcbPartNumber:" + sp.AssembledPcbPartNumber + "&"
                + "AssembledPcbVersion:" + sp.AssembledPcbVersion + "&"
                + "SchematicPartNumber:" + sp.SchematicPartNumber + "&"
                + "SchematicVersion:" + sp.SchematicPcbVersion + "&"
                + "SerialNumber:" + sp.SerialNumber + "&"
                + "ManufacturerNumber:" + mfn + "&"
                + "ManufacturingDate:" + sp.ManufacturingDate + "&"
                + "AssembledPcbManufacturingDate:" + sp.AssembledPcbManufacturingDate
                + "]";

            // 可选：与配置文件比对
            string cmp = "NO_CONFIG";
            string cfgPath = ResolveConfigPath(d);
            if (File.Exists(cfgPath))
            {
                var cfg = LoadTraceConfig(cfgPath, out _);
                if (cfg.Count > 0)
                {
                    Func<string, uint> get = key => uint.TryParse(cfg.TryGetValue(key, out var v) ? v : "", out var n) ? n : 0U;
                    bool eq =
                        sp.PartNumber == get("PartNumber")
                     && sp.Version == VersionToUInt(cfg.TryGetValue("Version", out var vs) ? vs : "")
                     && sp.BarePcbPartNumber == get("BarePcbPartNumber")
                     && sp.BarePcbVersion == VersionToUInt(cfg.TryGetValue("BarePcbVersion", out var bv) ? bv : "")
                     && sp.AssembledPcbPartNumber == get("AssembledPcbPartNumber")
                     && sp.AssembledPcbVersion == VersionToUInt(cfg.TryGetValue("AssembledPcbVersion", out var av) ? av : "")
                     && sp.SchematicPartNumber == get("SchematicPartNumber")
                     && sp.SchematicPcbVersion == VersionToUInt(cfg.TryGetValue("SchematicVersion", out var sv) ? sv : "")
                     && sp.ManufacturerNumber == ManufacturerToUInt(cfg.TryGetValue("ManufacturerNumber", out var mf) ? mf : "");
                    cmp = eq ? "MATCH" : "MISMATCH";
                }
            }

            bool partOk = string.IsNullOrWhiteSpace(a) || sp.PartNumber.ToString() == a.Trim();
            c = val + "&校验:" + cmp;
            _trace = td;
            return R(partOk);   // 传 a 时校验料号；不传时只要读成功即 pass
        }

        /// <summary>读回 DUT 的 TraceData 与期望对象逐字段比对（仅 Table 1 列出字段）。</summary>
        private bool CompareTraceWith(TraceData expected, out string c)
        {
            c = "";
            try
            {
                var r = _com._fmpProtobuf.V2.ReadTraceDataAsync().Result;
                if (r.ReturnCode != ReturnCode.NoError || r.Payload.Subproducts.Count == 0)
                { c = "READBACK_ERROR:" + r.ReturnCode; return false; }
                var e = expected.Subproducts[0];
                var g = r.Payload.Subproducts[0];
                bool eq =
                       e.PartNumber == g.PartNumber
                    && e.Version == g.Version
                    && e.BarePcbPartNumber == g.BarePcbPartNumber
                    && e.BarePcbVersion == g.BarePcbVersion
                    && e.AssembledPcbPartNumber == g.AssembledPcbPartNumber
                    && e.AssembledPcbVersion == g.AssembledPcbVersion
                    && e.SchematicPartNumber == g.SchematicPartNumber
                    && e.SchematicPcbVersion == g.SchematicPcbVersion
                    && e.SerialNumber == g.SerialNumber
                    && e.ManufacturerNumber == g.ManufacturerNumber;
                c = eq ? "MATCH" : "MISMATCH";
                return eq;
            }
            catch (Exception ex) { Log(ex.ToString()); c = "EXCEPTION:" + ex.Message; return false; }
        }

        // =====================================================================
        // 模式 / Trace（step 16~22）
        // =====================================================================

        string EnterTestMode(string a, string b, out string c, string d = "") =>
            R(TryMode(DeviceMode.Types.Mode.Test, TEST_MODE_KEY, out c));

        string ResetEeprom(string a, string b, out string c, string d = "") =>
            R(TryCommand(TmCommand.Types.Key.ResetEeprom, out c));

        string ReadTraceData(string a, string b, out string c, string d = "")
        {
            try
            {
                var r = _com._fmpProtobuf.V2.ReadTraceDataAsync().Result;
                if (r.ReturnCode != ReturnCode.NoError) { c = "READ_ERROR:" + r.ReturnCode; return "fail"; }
                _trace = r.Payload;
                c = "SAVED";
                return "pass";
            }
            catch (Exception ex) { Log(ex.ToString()); c = "EXCEPTION:" + ex.Message; return "fail"; }
        }

        string SetTraceSerial(string a, string b, out string c, string d = "")
        {
            if (_trace == null || _trace.Subproducts.Count == 0) { c = "NO_TRACE"; return "fail"; }
            ulong sn = ulong.TryParse(a, out var s) ? s : (ulong)UnixSeconds(DateTime.Now);
            _trace.Subproducts[0].SerialNumber = sn;   // Table 1: SerialNumber = unique decimal ID
            c = sn.ToString();
            return "pass";
        }

        string UnlockPdat(string a, string b, out string c, string d = "") =>
            R(TryMode(DeviceMode.Types.Mode.Pdat, PDAT_MODE_KEY, out c));

        string WriteTraceData(string a, string b, out string c, string d = "")
        {
            // 依赖：step20 已进入 PDAT（UnlockPdat）；Trace 由 step18/19 准备。
            if (_trace == null) { c = "NO_TRACE"; return "fail"; }
            try
            {
                var r = _com._fmpProtobuf.V2.WriteTraceDataAsync(_trace).Result;
                if (r.ReturnCode != ReturnCode.NoError) { c = "WRITE_ERROR:" + r.ReturnCode; return "fail"; }
                c = "NOERROR";
                return "pass";
            }
            catch (Exception ex) { Log(ex.ToString()); c = "EXCEPTION:" + ex.Message; return "fail"; }
        }

        string ValidateTrace(string a, string b, out string c, string d = "") => CompareTrace(out c);

        private string CompareTrace(out string c)
        {
            if (_trace == null) { c = "NO_TRACE"; return "fail"; }
            try
            {
                var r = _com._fmpProtobuf.V2.ReadTraceDataAsync().Result;
                if (r.ReturnCode != ReturnCode.NoError) { c = "READ_ERROR:" + r.ReturnCode; return "fail"; }
                if (r.Payload.Subproducts.Count == 0) { c = "NO_SUBPRODUCT"; return "fail"; }

                var exp = _trace.Subproducts[0];
                var got = r.Payload.Subproducts[0];
                bool eq = exp.PartNumber == got.PartNumber
                       && exp.Version == got.Version
                       && exp.BarePcbPartNumber == got.BarePcbPartNumber
                       && exp.BarePcbVersion == got.BarePcbVersion
                       && exp.AssembledPcbPartNumber == got.AssembledPcbPartNumber
                       && exp.AssembledPcbVersion == got.AssembledPcbVersion
                       && exp.SchematicPartNumber == got.SchematicPartNumber
                       && exp.SchematicPcbVersion == got.SchematicPcbVersion
                       && exp.SerialNumber == got.SerialNumber
                       && exp.ManufacturerNumber == got.ManufacturerNumber;
                c = eq ? "MATCH" : "MISMATCH";
                return R(eq);
            }
            catch (Exception ex) { Log(ex.ToString()); c = "EXCEPTION:" + ex.Message; return "fail"; }
        }

        // =====================================================================
        // 基础功能（step 23~29）
        // =====================================================================

        string VdcLink(string a, string b, out string c, string d = "") =>
            CheckIntTolerance(TmValue.Types.Key.DcLinkVoltageMv, 60000, 0.10, a, b, out c);

        string Supply15V(string a, string b, out string c, string d = "") =>
            CheckIntTolerance(TmValue.Types.Key.SupplyVoltage15VMv, 16000, 0.05, a, b, out c);

        string GridFrequency(string a, string b, out string c, string d = "") =>
            R(TryReadInt(TmValue.Types.Key.GridFrequencyHz, out _, out c));   // PDF: Return = tbd，仅上报实测值

        string SpeedPoti(string a, string b, out string c, string d = "") =>
            R(TryReadInt(TmValue.Types.Key.SpeedPotentiometerMv, out _, out c)); // PDF: tbd，仅上报

        string AccSensor(string a, string b, out string c, string d = "") =>
            CheckIntTolerance(TmValue.Types.Key.TestReadAccSensor, 9810, 0.05, a, b, out c);

        string PaddleSensor(string a, string b, out string c, string d = "") =>
            R(TryReadInt(TmValue.Types.Key.TriggerSwitchMv, out _, out c));   // PDF: tbd，仅 IC8 装配时有效

        string TempIgbt(string a, string b, out string c, string d = "") =>
            CheckIntRange(TmValue.Types.Key.ElectronicTemp100Mc, ParamInt(a, 200), ParamInt(b, 300), out c);

        // =====================================================================
        // 灯 / Flash（step 30~34）
        // =====================================================================

        string LightOn(string a, string b, out string c, string d = "") =>
            R(TryCommand(TmCommand.Types.Key.SetLightOn, out c, new BoolValue { Value = true }));

        string LightOff(string a, string b, out string c, string d = "") =>
            R(TryCommand(TmCommand.Types.Key.SetLightOn, out c, new BoolValue { Value = false }));

        // PDF 步骤 34 写为 SetTmCommandAsync(KEY_TEST_EXTERNAL_FLASH) Return = true，
        // 但 SDK 2.0.2 中 TestExternalFlash 仅为 TmValue（参见 FestoolCom.set_flash_state），
        // 故此处按读取 bool 值实现；如后续 SDK 提供同名 TmCommand，可据此切换。
        string FlashTest(string a, string b, out string c, string d = "") =>
            CheckBool(TmValue.Types.Key.TestExternalFlash, ParamBool(a, true), out c);

        // =====================================================================
        // 开关状态（step 36~46）
        // =====================================================================

        string TriggerSwOn(string a, string b, out string c, string d = "") =>
            CheckBool(TmValue.Types.Key.TriggerSwitchOn, ParamBool(a, true), out c);

        string TriggerSwOff(string a, string b, out string c, string d = "") =>
            CheckBool(TmValue.Types.Key.TriggerSwitchOn, ParamBool(a, false), out c);

        string PowerSwOn(string a, string b, out string c, string d = "") =>
            CheckBool(TmValue.Types.Key.PowerSwitchOn, ParamBool(a, true), out c);

        string PowerSwOff(string a, string b, out string c, string d = "") =>
            CheckBool(TmValue.Types.Key.PowerSwitchOn, ParamBool(a, false), out c);

        string LightSwOn(string a, string b, out string c, string d = "") =>
            CheckBool(TmValue.Types.Key.LightSwitchOn, ParamBool(a, true), out c);

        string LightSwOff(string a, string b, out string c, string d = "") =>
            CheckBool(TmValue.Types.Key.LightSwitchOn, ParamBool(a, false), out c);

        // =====================================================================
        // 相电流偏置（step 47~48）
        // =====================================================================

        string OffsetPhaseV(string a, string b, out string c, string d = "") =>
            CheckIntRange(TmValue.Types.Key.OffsetPhaseVMv, ParamInt(a, -150), ParamInt(b, 150), out c);

        string OffsetPhaseW(string a, string b, out string c, string d = "") =>
            CheckIntRange(TmValue.Types.Key.OffsetPhaseWMv, ParamInt(a, -150), ParamInt(b, 150), out c);

        // =====================================================================
        // 功率级 / PWM（step 49~74）
        // 说明：PDF 写 "-8500 < Return < -11500"（上下限倒置），此处归一化为 [-11500, -8500]。
        // =====================================================================

        string ReduceOcpOff(string a, string b, out string c, string d = "") =>
            R(TryCommand(TmCommand.Types.Key.ReduceOvercurrentLimitOn, out c, new BoolValue { Value = false }));

        string ReduceOcpOn(string a, string b, out string c, string d = "") =>
            R(TryCommand(TmCommand.Types.Key.ReduceOvercurrentLimitOn, out c, new BoolValue { Value = true }));

        string PwmOff(string a, string b, out string c, string d = "") =>
            R(TryCommand(TmCommand.Types.Key.SetPwmUVWOff, out c));

        string PwmUvOn(string a, string b, out string c, string d = "") =>
            R(TryCommand(TmCommand.Types.Key.SetPwmPhaseUVlow, out c));

        string PwmVwOn(string a, string b, out string c, string d = "") =>
            R(TryCommand(TmCommand.Types.Key.SetPwmPhaseVWlow, out c));

        string PwmWvOn(string a, string b, out string c, string d = "") =>
            R(TryCommand(TmCommand.Types.Key.SetPwmPhaseWVlow, out c));

        string CurrentV(string a, string b, out string c, string d = "") =>
            CheckIntRange(TmValue.Types.Key.CurrentPhaseVMa, ParamInt(a, -11500), ParamInt(b, -8500), out c);

        string CurrentW(string a, string b, out string c, string d = "") =>
            CheckIntRange(TmValue.Types.Key.CurrentPhaseWMa, ParamInt(a, -11500), ParamInt(b, -8500), out c);

        string FaultFalse(string a, string b, out string c, string d = "") =>
            CheckBool(TmValue.Types.Key.PowerstageFault, ParamBool(a, false), out c);

        string FaultTrue(string a, string b, out string c, string d = "") =>
            CheckBool(TmValue.Types.Key.PowerstageFault, ParamBool(a, true), out c);

        // =====================================================================
        // RFID 复核（step 78）
        // =====================================================================

        string RfidTraceCheck(string a, string b, out string c, string d = "") => CompareTrace(out c);
    }
}
