using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using IniParser.Model;
using testapp.glob_set;
using testapp.mylib;

namespace testapp.test_cases
{
    public class th9130_hipot_pj : IDefaultAction, IDisposable
    {
        testcase_dll tc;
        string id = "";
        hipot_tonghui9130 _th9130;

        // 配置在内部后台线程执行，构造函数快速返回，不阻塞窗体初始化/测试文档加载。
        // _startupDone 供测试函数在真正触发前等待配置就绪（通常早已完成，等待几乎瞬时）。
        private readonly ManualResetEventSlim _startupDone = new ManualResetEventSlim(false);
        private volatile bool _startupOk = false;
        private int _expectedSteps = 0;

        // 配置文件名带 [TH_9130_HIPOT] 内容指纹，ini 改了会自动使用新的 .sta
        private string _configHash = "";
        private string _configFile = "TH9130_PROJ";

        // 测试项间隔 3 秒，由仪器自己的项间保持实现：
        // 手册 4.2.4.1 SYST:MEA:STEPHOLD，范围 0.1~99.9s，精度 0.1s。
        // 只在启动 / reload_config 时设置，测试过程不发配置命令、不加软件等待。
        private const string StepHoldCommand = "SYST:MEA:STEPHOLD 3.0";

        // OSC 结果判定原则（用户现场确认）：仪器读回的测量终态就是质量事实，如实上报，不重试、不掩盖。
        // 现场：OSC 测试时 DANGER 灯闪烁(确实输出高压)，1.3mm 间距偶发击穿放电，伴随"啪"的放电声，
        // 读数表现为 0.000e+00 Short fail 或电容偏大 Shortline fail。
        // 因此一旦拿到仪器读回的有效终态(PASS/FAIL)，立即如实返回，绝不再 STOP+重试把它覆盖成 PASS。
        // 只有"完全没拿到任何测量终态"时(测试未启动 No test / 通信异常 / 页面时序 / 空结果)，
        // 才做有限次重试以恢复一次有效测量；这类异常不是仪器的质量结论。
        // 可在 setup.ini [TH_9130_HIPOT] 段配置(仅控制上述非测量异常的重试)：
        //   osc_dischargeprotect = 1    (1=允许非测量异常重试, 0=关闭)
        //   osc_discharge_wait_ms = 4000 (每次重试前的等待毫秒)
        //   osc_discharge_retry_max = 3  (最多重试次数)
        private bool _oscDischargeProtect = true;
        private int _oscDischargeWaitMs = 4000;
        private int _oscDischargeRetryMax = 3;

        /// <summary>
        /// 构造函数：根据运行目录 setup.ini 的 [setport] 打开串口并计算配置指纹，
        /// 随即返回；耗时的仪器配置（.sta 加载/逐条配置 + FinishStartup）放到内部后台线程，
        /// 不阻塞窗体初始化、调试信息通道和测试文档加载。
        /// 配置完成后置 _startupDone / _startupOk；测试函数触发前等待该就绪信号。
        /// </summary>
        public th9130_hipot_pj(testcase_dll _tc)
        {
            tc = _tc;

            try
            {
                var ini = glob_ini_instance.getInstance().getSetupIniData;
                string port = ini["setport"]["tonghu_th9130_port"];
                int baud = int.Parse(ini["setport"]["tonghu_th9130_port_baudrate"]);
                _th9130 = new hipot_tonghui9130(port, baud);

                Dictionary<string, string> stepDict = ReadStepConfig(ini);
                _configHash = ConfigHash(stepDict);
                _configFile = "TH9130_PROJ_" + _configHash;
                _expectedSteps = stepDict.Count;

                // OSC 放电防护参数（可选配置，缺省值见字段定义）
                if (ini.Sections.ContainsSection("TH_9130_HIPOT"))
                {
                    var sec = ini["TH_9130_HIPOT"];
                    int prot;
                    if (int.TryParse(sec["osc_dischargeprot"], out prot)) _oscDischargeProtect = prot != 0;
                    int waitMs;
                    if (int.TryParse(sec["osc_discharge_wait_ms"], out waitMs) && waitMs >= 0) _oscDischargeWaitMs = waitMs;
                    int retryMax;
                    if (int.TryParse(sec["osc_discharge_retry_max"], out retryMax) && retryMax >= 0) _oscDischargeRetryMax = retryMax;
                }
                utility_func.callbackdebuginfo(
                    $"[th9130_hipot_pj] measured verdict=authoritative(no retry on real FAIL), non-measure retry protect={_oscDischargeProtect}, wait={_oscDischargeWaitMs}ms, retryMax={_oscDischargeRetryMax}");

                // 捕获到局部变量供后台线程使用，避免闭包读 this 的字段被后续 reload 改动
                string configFile = _configFile;
                int expectedSteps = _expectedSteps;

                utility_func.callbackdebuginfo($"[th9130_hipot_pj] opened {port}@{baud}, start background config");

                Task.Factory.StartNew(() =>
                {
                    try
                    {
                        bool configured;
                        if (_th9130.LoadSavedConfig(configFile, expectedSteps))
                        {
                            configured = true;
                            utility_func.callbackdebuginfo(
                                $"[th9130] loaded saved config {configFile}.sta");
                        }
                        else
                        {
                            utility_func.callbackdebuginfo(
                                $"[th9130] saved config {configFile}.sta not found or invalid, configuring instrument...");
                            configured = LoadConfigFromIni(_th9130, ini, configFile);
                        }

                        // 启动时一次性设好 FETCh:AUTO / AFTERFAIL / TRGMODE / MEAMODE / *STOP / TEST 页面
                        _startupOk = configured && _th9130.FinishStartup();

                        // .sta 加载会覆盖系统设置，项间保持必须在 FinishStartup 之后再设
                        if (_startupOk && !ApplyStepHold())
                            utility_func.callbackdebuginfo("[th9130] warning: STEPHOLD 3.0s was not applied");

                        utility_func.callbackdebuginfo($"[th9130] background config done ok={_startupOk}");
                    }
                    catch (Exception ex)
                    {
                        _startupOk = false;
                        utility_func.callbackdebuginfo($"[th9130] background config error: {ex.Message}");
                    }
                    finally
                    {
                        _startupDone.Set();
                    }
                });
            }
            catch (Exception ex)
            {
                _startupOk = false;
                _startupDone.Set();
                utility_func.callbackdebuginfo(
                    $"[th9130_hipot_pj] create failed: {ex.Message}");
            }

            // 注册函数（会设置 id）+ 默认动作；不等待后台配置
            add_func_to_libs();
            InsertDefaultAction();
        }

        /// <summary>
        /// 等待启动配置就绪。正常情况后台早已跑完，几乎瞬时返回。
        /// 不能用 Application.DoEvents：测试函数在后台线程执行，DoEvents 无效；
        /// 这里用事件等待，UI 消息循环不受影响，不会与 callbackdebuginfo 互等。
        /// </summary>
        private bool WaitStartup(int timeoutMs = 30000)
        {
            if (!_startupDone.IsSet)
            {
                utility_func.callbackdebuginfo("[th9130] wait startup config...");
                if (!_startupDone.Wait(timeoutMs))
                {
                    utility_func.callbackdebuginfo("[th9130] startup config timeout");
                    return false;
                }
            }
            return _startupOk;
        }

        /// <summary>
        /// 设置仪器项间保持(测试项间隔)为 3.0s：手册 4.2.4.1 SYST:MEA:STEPHOLD，
        /// 范围 0.1~99.9s，精度 0.1s。设置类命令无响应，这里用查询回读确认。
        /// 必须在 .sta 加载 / FinishStartup 之后调用（加载文件会覆盖系统设置），
        /// 只在启动和 reload_config 时调用，测试过程中不发配置命令。
        /// </summary>
        private bool ApplyStepHold()
        {
            try
            {
                if (_th9130 == null || !_th9130.IsOpen) return false;

                _th9130.DiscardInBuffer();
                _th9130.WriteLine(StepHoldCommand);
                Thread.Sleep(250);          // 与驱动层 SendCmd 的命令间隔一致
                _th9130.DiscardInBuffer();

                _th9130.WriteLine("SYST:MEA:STEPHOLD?");
                Thread.Sleep(250);
                int oldTimeout = _th9130.ReadTimeout;
                string value = "";
                try
                {
                    _th9130.ReadTimeout = 1000;
                    value = _th9130.ReadLine().Trim();
                }
                catch (TimeoutException)
                {
                    value = "";
                }
                finally
                {
                    _th9130.ReadTimeout = oldTimeout;
                }

                double got;
                bool ok = double.TryParse(value, NumberStyles.Float,
                                          CultureInfo.InvariantCulture, out got)
                          && Math.Abs(got - 3.0) < 0.05;
                utility_func.callbackdebuginfo(
                    $"[th9130] STEPHOLD set 3.0s, readback='{value}', ok={ok}");
                return ok;
            }
            catch (Exception ex)
            {
                utility_func.callbackdebuginfo($"[th9130] set STEPHOLD error: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 读取运行目录 setup.ini 的 [TH_9130_HIPOT] 段。
        /// </summary>
        private static Dictionary<string, string> ReadStepConfig(IniData ini)
        {
            var stepDict = new Dictionary<string, string>();
            if (ini == null || !ini.Sections.ContainsSection("TH_9130_HIPOT"))
                return stepDict;

            foreach (KeyData vpm in ini["TH_9130_HIPOT"])
                stepDict[vpm.KeyName] = vpm.Value;

            return stepDict;
        }

        /// <summary>
        /// 用配置内容生成短指纹：ini 改了，.sta 文件名就会变，避免加载到旧配置。
        /// </summary>
        private static string ConfigHash(Dictionary<string, string> stepDict)
        {
            var sb = new StringBuilder();
            foreach (var kv in stepDict.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                sb.Append(kv.Key.Trim());
                sb.Append('=');
                sb.Append((kv.Value ?? "").Trim());
                sb.Append(';');
            }

            using (var sha = SHA256.Create())
            {
                byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
                string hash = BitConverter.ToString(bytes).Replace("-", "");
                return hash.Substring(0, 8).ToUpperInvariant();
            }
        }

        public void add_func_to_libs()
        {
            id = "th9130_";

            tc.funcs.Add(id + "start_test", start_test);
            tc.funcs.Add(id + "start_step", start_step);
            tc.funcs.Add(id + "stop_test", stop_test);
            tc.funcs.Add(id + "reload_config", reload_config);
        }

        /// <summary>
        /// 从运行目录 setup.ini 的 [TH_9130_HIPOT] 段加载测试步骤配置。
        /// 配置项格式：step1 = PRJ OSC ;OSC:OPEN 50;OSC:SHOT 150;...
        /// </summary>
        private bool LoadConfigFromIni(hipot_tonghui9130 dev, IniData ini, string saveFileName)
        {
            if (dev == null || ini == null) return false;

            if (!ini.Sections.ContainsSection("TH_9130_HIPOT"))
            {
                utility_func.callbackdebuginfo("[th9130] [TH_9130_HIPOT] section not found in setup.ini");
                return false;
            }

            var stepDict = ReadStepConfig(ini);
            if (stepDict.Count == 0)
            {
                utility_func.callbackdebuginfo("[th9130] [TH_9130_HIPOT] is empty");
                return false;
            }

            utility_func.callbackdebuginfo($"[th9130] Loading {stepDict.Count} steps from setup.ini...");

            bool ok = dev.LoadConfigFromDictionary(stepDict, saveFileName);
            utility_func.callbackdebuginfo(ok
                ? "[th9130] Config loaded successfully"
                : "[th9130] Config load FAILED");
            return ok;
        }

        /// <summary>
        /// 启动全步骤安规测试并读取结果。
        /// 启动时配置与系统设置已全部完成；这里只做 FUNC:START 触发 + 收集结果 + 解析，
        /// 不再等待配置、不再回读设置、不再切页面。
        /// a/b/d: 保留；c: out — 返回详细结果字符串。
        /// 返回 "pass"（所有步骤 PASS）或 "fail"（任一步骤 FAIL 或通信异常）。
        /// </summary>
        private string start_test(string a, string b, out string c, string d)
        {
            c = "fail";
            try
            {
                if (_th9130 == null) { c = "th9130_is_null"; return "fail"; }
                if (!WaitStartup()) { c = "startup_not_ready"; return "fail"; }

                utility_func.callbackdebuginfo("[th9130] Start full test...");

                // 只发触发命令，步骤数用启动时缓存的值
                int started = _th9130.StartTest();
                utility_func.callbackdebuginfo($"[th9130] start_test: FUNC:START sent, ret={started}");
                if (started != 1)
                {
                    c = "start_command_error";
                    return "fail";
                }

                utility_func.callbackdebuginfo("[th9130] start_test: reading result...");
                string result = _th9130.GetResult(_expectedSteps);
                utility_func.callbackdebuginfo($"[th9130] start_test: result read done, len={(result == null ? 0 : result.Length)}");

                if (result == "trigmode_error")
                {
                    c = "trigmode_error";
                    return "fail";
                }

                if (result == "comm err")
                {
                    c = "comm_error";
                    return "fail";
                }

                c = result.Replace("\n", " ").Replace("\r", " ");

                var stepResults = _th9130.ParseResult(result);
                if (stepResults.Count == 0)
                {
                    utility_func.callbackdebuginfo("[th9130] No steps in result");
                    return "fail";
                }

                bool allPass = true;
                foreach (var kv in stepResults)
                {
                    utility_func.callbackdebuginfo($"[th9130] Step {kv.Key}: {kv.Value}");
                    if (kv.Value != "PASS") allPass = false;
                }

                utility_func.callbackdebuginfo(allPass ? "[th9130] ALL PASS" : "[th9130] HAS FAIL");
                return allPass ? "pass" : "fail";
            }
            catch (Exception ex)
            {
                utility_func.callbackdebuginfo($"[th9130] start_test error: {ex.Message}");
                c = ex.Message;
                return "fail";
            }
        }

        /// <summary>
        /// 单步测试：只测 .sproj 参数列(d)指定的那一步（仪器启动时已固定为单步模式）。
        /// d 支持纯步骤号，如 "1" / "2" / "3" / "4"；也兼容 "step1" 之类前缀写法。
        /// 只做触发 + 收集该步结果 + 解析，不再回读设置或切页面。
        /// 测试项间隔由仪器 STEPHOLD 3.0 控制，此处不加任何软件等待。
        /// c: out 详细结果字符串；返回 "pass"/"fail"。
        /// </summary>
        private string start_step(string a, string b, out string c, string d)
        {
            c = "fail";
            try
            {
                if (_th9130 == null) { c = "th9130_is_null"; return "fail"; }
                if (!WaitStartup()) { c = "startup_not_ready"; return "fail"; }

                int stepNum = ParseStepNumber(d);
                if (stepNum < 1)
                {
                    c = "invalid_step_param";
                    utility_func.callbackdebuginfo($"[th9130] start_step: invalid step param '{d}'");
                    return "fail";
                }

                utility_func.callbackdebuginfo($"[th9130] start_step: STEP {stepNum}");

                // 单次尝试：触发 + 取该步终态 + 解析。
                // 用局部变量传递详细结果（out 参数 c 不能在 lambda 中赋值）。
                // lastIsMeasured：本次是否拿到"仪器读回的有效测量终态(PASS/FAIL)"。
                //   true  -> 这是质量结论，必须如实上报，不重试、不掩盖；
                //   false -> 只是非测量异常(测试未启动/通信/页面/空结果)，可有限重试恢复一次测量。
                string lastDetail = "";
                bool lastIsMeasured = false;
                Func<string> once = () =>
                {
                    lastIsMeasured = false;
                    int started = _th9130.StartStep(stepNum);
                    if (started != 1) { lastDetail = "start_command_error"; return "fail"; }

                    // onlyStep 限定只接受该步终态，忽略 FETCh? 回带的其它步骤锁存结果
                    string result = _th9130.GetResult(1, stepNum);
                    utility_func.callbackdebuginfo($"[th9130] start_step: result len={(result == null ? 0 : result.Length)}");

                    if (result == "trigmode_error") { lastDetail = "trigmode_error"; return "fail"; }
                    if (result == "comm err") { lastDetail = "comm_error"; return "fail"; }

                    lastDetail = result.Replace("\n", " ").Replace("\r", " ");

                    var stepResults = _th9130.ParseResult(result);
                    if (!stepResults.ContainsKey(stepNum))
                    {
                        utility_func.callbackdebuginfo($"[th9130] start_step: no measurement verdict for step {stepNum}");
                        return "fail";
                    }

                    string st = stepResults[stepNum];
                    lastIsMeasured = true;   // 仪器确实回传了该步终态
                    utility_func.callbackdebuginfo($"[th9130] start_step: step {stepNum} = {st}");
                    return st == "PASS" ? "pass" : "fail";
                };

                string verdict = once();
                c = lastDetail;

                // ★ 核心：仪器读回的有效终态就是质量事实，如实上报，绝不重试掩盖。
                // 典型：step 1:OSC 0.000e+00 Short fail —— 现场确认伴随真实高压放电，必须判 FAIL。
                if (lastIsMeasured)
                {
                    utility_func.callbackdebuginfo(
                        $"[th9130] measured verdict is authoritative, report as-is (no retry): "
                        + $"step {stepNum} = {verdict.ToUpper()}, detail={lastDetail}");
                    return verdict;
                }

                if (verdict == "pass") return "pass";   // 正常不会到此(pass 必带 lastIsMeasured)

                // 到这里说明"完全没有拿到任何测量终态"，属于非测量类异常：
                //  *STOP 后显示页面被切到 SYST，FUNC:START 在 SYST 页被忽略 -> 全程 "No test"/空结果；
                //  或 StartStep 页面确认失败(-1)、通信异常。
                // 底层 StartStep 已在触发前强制回 TEST 页，这里作为第二道防线做有限次重试，
                // 目的是恢复"一次有效测量"；一旦拿到终态(PASS 或 FAIL)立即如实返回，不再覆盖。
                bool nonMeasLike = false;
                string detail = lastDetail ?? "";
                if (detail.IndexOf("No test", StringComparison.OrdinalIgnoreCase) >= 0
                    || detail.IndexOf("start_command_error", StringComparison.OrdinalIgnoreCase) >= 0
                    || detail.Length == 0)
                    nonMeasLike = true;

                bool isOscStep = (stepNum == 1);
                if (!_oscDischargeProtect || !isOscStep || !nonMeasLike)
                    return verdict;

                utility_func.callbackdebuginfo(
                    $"[th9130] no measurement verdict on step {stepNum} (non-measure anomaly), "
                    + $"retry to obtain one valid measurement (wait={_oscDischargeWaitMs}ms, retryMax={_oscDischargeRetryMax})");

                for (int attempt = 1; attempt <= _oscDischargeRetryMax; attempt++)
                {
                    try
                    {
                        _th9130.StopTest();
                        utility_func.callbackdebuginfo(
                            $"[th9130] recovery {attempt}/{_oscDischargeRetryMax}: "
                            + $"STOP sent, waiting {_oscDischargeWaitMs}ms");
                    }
                    catch (Exception ex)
                    {
                        utility_func.callbackdebuginfo($"[th9130] STOP on recovery error: {ex.Message}");
                    }
                    if (_oscDischargeWaitMs > 0) Thread.Sleep(_oscDischargeWaitMs);

                    verdict = once();
                    c = lastDetail;

                    // 一旦拿到仪器读回的终态(无论 PASS/FAIL)，立即如实上报，不再重试、不再覆盖
                    if (lastIsMeasured)
                    {
                        utility_func.callbackdebuginfo(
                            $"[th9130] obtained a measured verdict after {attempt} retry(ies): "
                            + $"step {stepNum} = {verdict.ToUpper()}, detail={lastDetail}");
                        return verdict;
                    }
                    utility_func.callbackdebuginfo(
                        $"[th9130] retry {attempt}/{_oscDischargeRetryMax} still no measurement: {lastDetail}");
                }

                // 重试耗尽仍无任何测量终态：如实判 FAIL(通信/时序故障，不是把放电掩盖成 PASS)
                c = lastDetail;
                utility_func.callbackdebuginfo(
                    $"[th9130] no measurement verdict after {_oscDischargeRetryMax} retries, FAIL: {lastDetail}");
                return "fail";
            }
            catch (Exception ex)
            {
                utility_func.callbackdebuginfo($"[th9130] start_step error: {ex.Message}");
                c = ex.Message;
                return "fail";
            }
        }

        /// <summary>
        /// 从 .sproj 参数列解析步骤号：支持 "1" / "step1" / "STEP 1" 等写法。
        /// 解析失败返回 -1。
        /// </summary>
        private static int ParseStepNumber(string parameter)
        {
            string s = (parameter ?? "").Trim();
            if (s.StartsWith("step", StringComparison.OrdinalIgnoreCase))
                s = s.Substring(4).Trim();
            int n;
            if (int.TryParse(s, out n) && n >= 1)
                return n;
            return -1;
        }

        /// <summary>
        /// 停止测试（紧急停止）
        /// </summary>
        private string stop_test(string a, string b, out string c, string d)
        {
            c = "fail";
            try
            {
                if (_th9130 == null) { c = "th9130_is_null"; return "fail"; }

                int ret = _th9130.StopTest();
                c = ret == 1 ? "pass" : "fail";
                utility_func.callbackdebuginfo($"[th9130] Stop test: {c}");
                return c;
            }
            catch (Exception ex)
            {
                utility_func.callbackdebuginfo($"[th9130] stop_test error: {ex.Message}");
                c = ex.Message;
                return "fail";
            }
        }

        /// <summary>
        /// 重新从 setup.ini 加载配置并重新执行启动收尾（运行时手动刷新）。
        /// 同步执行，返回真实结果。
        /// </summary>
        private string reload_config(string a, string b, out string c, string d)
        {
            c = "fail";
            try
            {
                if (_th9130 == null) { c = "th9130_is_null"; return "fail"; }

                // 等启动配置结束，避免与后台线程同时操作串口
                if (!WaitStartup()) { c = "startup_not_ready"; return "fail"; }

                var ini = glob_ini_instance.getInstance().getSetupIniData;
                var stepDict = ReadStepConfig(ini);
                string newHash = ConfigHash(stepDict);
                string newFile = "TH9130_PROJ_" + newHash;

                bool ok = LoadConfigFromIni(_th9130, ini, newFile);
                ok = ok && _th9130.FinishStartup();
                if (ok && !ApplyStepHold())
                    utility_func.callbackdebuginfo("[th9130] warning: STEPHOLD 3.0s was not applied");

                if (ok)
                {
                    _configHash = newHash;
                    _configFile = newFile;
                    _expectedSteps = stepDict.Count;
                    _startupOk = true;
                }
                c = ok ? "pass" : "fail";
                return c;
            }
            catch (Exception ex)
            {
                utility_func.callbackdebuginfo($"[th9130] reload_config error: {ex.Message}");
                c = ex.Message;
                return "fail";
            }
        }

        public void InsertDefaultAction()
        {
            tc.dev_moren[id] = this;
        }

        public void ClosePorts()
        {
            try
            {
                if (_th9130 != null && _th9130.IsOpen) _th9130.Close();
            }
            catch { }
        }

        public void set_default_set()
        {
        }

        public void Dispose()
        {
            try { tc.dev_moren.Remove(id); } catch { }
            try { tc.funcs.Remove(id + "start_test"); } catch { }
            try { tc.funcs.Remove(id + "start_step"); } catch { }
            try { tc.funcs.Remove(id + "stop_test"); } catch { }
            try { tc.funcs.Remove(id + "reload_config"); } catch { }
            ClosePorts();
        }
    }
}
