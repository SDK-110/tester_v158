using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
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

        // 配置在后台线程执行，避免阻塞窗体加载；测试启动前等待它完成
        private readonly object _configLock = new object();
        private volatile bool _configDone = false;
        private volatile bool _configOk = false;
        private string _configError = "";

        // 配置文件名带 [TH_9130_HIPOT] 内容指纹，ini 改了会自动使用新的 .sta
        private string _configHash = "";
        private string _configFile = "TH9130_PROJ";

        /// <summary>
        /// 构造函数：根据运行目录 setup.ini 的 [setport] 打开串口，
        /// 随即在后台线程按 [TH_9130_HIPOT] 段配置测试步骤（不阻塞窗体），
        /// 并把测试函数注册到 tc.funcs、默认动作注册到 tc.dev_moren。
        /// 测试真正开始前 WaitConfigDone() 会等待后台配置完成。
        /// </summary>
        public th9130_hipot_pj(testcase_dll _tc)
        {
            tc = _tc;

            if (_th9130 == null)
            {
                try
                {
                    var ini = glob_ini_instance.getInstance().getSetupIniData;
                    string port = ini["setport"]["tonghu_th9130_port"];
                    int baud = int.Parse(ini["setport"]["tonghu_th9130_port_baudrate"]);
                    _th9130 = new hipot_tonghui9130(port, baud);

                    utility_func.callbackdebuginfo($"[th9130_hipot_pj] opened {port}@{baud}");

                    Dictionary<string, string> stepDict = ReadStepConfig(ini);
                    _configHash = ConfigHash(stepDict);
                    _configFile = "TH9130_PROJ_" + _configHash;
                    int expectedSteps = stepDict.Count;

                    // 后台检测：仪器里已有对应 .sta 就直接加载，没有才逐条配置并保存
                    Task.Factory.StartNew(() =>
                    {
                        try
                        {
                            if (_th9130.LoadSavedConfig(_configFile, expectedSteps))
                            {
                                _configOk = true;
                                utility_func.callbackdebuginfo(
                                    $"[th9130] loaded saved config {_configFile}.sta");
                            }
                            else
                            {
                                utility_func.callbackdebuginfo(
                                    $"[th9130] saved config {_configFile}.sta not found or invalid, configuring instrument...");
                                _configOk = LoadConfigFromIni(_th9130, ini, _configFile);
                            }
                        }
                        catch (Exception ex)
                        {
                            _configOk = false;
                            _configError = ex.Message;
                            utility_func.callbackdebuginfo($"[th9130] background config error: {ex.Message}");
                        }
                        finally
                        {
                            _configDone = true;
                        }
                    });
                }
                catch (Exception ex)
                {
                    _configDone = true;
                    _configError = ex.Message;
                    utility_func.callbackdebuginfo(
                        $"[th9130_hipot_pj] create th9130 failed: {ex.Message}");
                }
            }

            // 先注册函数（会设置 id），再把本对象加入 dev_moren 默认动作表
            add_func_to_libs();
            InsertDefaultAction();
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

        /// <summary>
        /// 等待后台配置完成，确保测试开始时步骤已写好。
        /// 返回 true 表示配置成功；false 表示配置失败或超时。
        /// </summary>
        private bool WaitConfigDone(int timeoutMs = 60000)
        {
            if (_configDone) return _configOk;

            utility_func.callbackdebuginfo("[th9130] wait config begin");

            DateTime deadline = DateTime.Now.AddMilliseconds(timeoutMs);
            while (!_configDone && DateTime.Now < deadline)
            {
                // 后台配置线程会调用 callbackdebuginfo -> SendMessage 到 UI 窗口。
                // 若 UI 线程只 Sleep 不处理消息，双方会互等，表现为 start_test 卡死。
                Application.DoEvents();
                System.Threading.Thread.Sleep(20);
            }

            if (!_configDone)
            {
                utility_func.callbackdebuginfo("[th9130] config timeout");
                return false;
            }
            if (!_configOk && !string.IsNullOrEmpty(_configError))
                utility_func.callbackdebuginfo($"[th9130] config error: {_configError}");

            utility_func.callbackdebuginfo($"[th9130] wait config end ok={_configOk}");
            return _configOk;
        }

        public void add_func_to_libs()
        {
            id = "th9130_";

            tc.funcs.Add(id + "start_test", start_test);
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
        /// a/b/d: 保留；c: out — 返回详细结果字符串。
        /// 返回 "pass"（所有步骤 PASS）或 "fail"（任一步骤 FAIL 或通信异常）。
        /// </summary>
        private string start_test(string a, string b, out string c, string d)
        {
            c = "fail";
            try
            {
                if (_th9130 == null) { c = "th9130_is_null"; return "fail"; }

                utility_func.callbackdebuginfo("[th9130] start_test: waiting config");

                // 等后台配置完成，确保测试用的步骤已经写进仪器
                if (!WaitConfigDone())
                {
                    c = "config_not_ready";
                    return "fail";
                }

                utility_func.callbackdebuginfo("[th9130] Start full test...");

                // 必须先读步骤数：StartTest 之后不能发任何查询，否则会丢弃回传结果
                int expected = _th9130.GetStepCount();
                utility_func.callbackdebuginfo($"[th9130] start_test: expected steps={expected}");

                // 先发 FUNC:START，再接收仪器自动回传的各步骤结果
                int started = _th9130.StartTest();
                utility_func.callbackdebuginfo($"[th9130] start_test: FUNC:START sent, ret={started}");
                if (started != 1)
                {
                    c = "start_command_error";
                    return "fail";
                }

                utility_func.callbackdebuginfo("[th9130] start_test: reading result...");
                string result = _th9130.GetResult(expected > 0 ? expected : 0);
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
        /// 重新从 setup.ini 加载配置（运行时手动刷新），同步执行并返回真实结果
        /// </summary>
        private string reload_config(string a, string b, out string c, string d)
        {
            c = "fail";
            try
            {
                if (_th9130 == null) { c = "th9130_is_null"; return "fail"; }

                // reload 由测试脚本调用，必须等上一次后台配置结束，避免串口并发
                WaitConfigDone();

                var ini = glob_ini_instance.getInstance().getSetupIniData;
                var stepDict = ReadStepConfig(ini);
                string newHash = ConfigHash(stepDict);
                string newFile = "TH9130_PROJ_" + newHash;
                lock (_configLock)
                {
                    _configHash = newHash;
                    _configFile = newFile;
                    _configDone = false;
                    _configOk = false;
                    _configError = "";
                    _configOk = LoadConfigFromIni(_th9130, ini, _configFile);
                    _configDone = true;
                }
                c = _configOk ? "pass" : "fail";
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
            try { tc.funcs.Remove(id + "stop_test"); } catch { }
            try { tc.funcs.Remove(id + "reload_config"); } catch { }
            ClosePorts();
        }
    }
}
