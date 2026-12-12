using System;
using System.Collections.Generic;
using System.IO.Ports;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace testapp
{
    /// <summary>
    /// 同惠 TH9130/TH9131 多功能安规综合分析仪驱动
    /// 串口 9600-8-N-1，命令以回车换行 CRLF(\r\n) 结束。
    /// 实机 Ver1.69 验证要点：
    ///   - 步骤增删必须写成 FUNC:SOUR:STEP &lt;n&gt;:INS / :DEL（空格），
    ///     手册里的 STEP_&lt;n&gt; 下划线写法无效。
    ///   - 设置类命令无文本响应，必须通过查询回读来校验。
    ///   - 仪器至少保留 1 个步骤，无法删除到 0。
    /// </summary>
    public class hipot_tonghui9130 : SerialPort
    {
        public hipot_tonghui9130(string port, int baudrate = 9600) : base(port)
        {
            base.BaudRate = baudrate;
            base.Parity = Parity.None;
            base.StopBits = StopBits.One;
            base.DataBits = 8;
            base.Handshake = Handshake.None;
            base.RtsEnable = true;
            base.NewLine = "\r\n";              // 回车换行
            base.WriteTimeout = 3000;
            base.ReadTimeout = 120000;          // 耐压测试可能较长
            base.Open();
        }

        // 仪器 SCPI 解析需要时间，命令间隔过短会导致响应错位
        private const int CmdGapMs = 250;

        private string Query(string cmd)
        {
            this.DiscardInBuffer();
            this.WriteLine(cmd);
            System.Threading.Thread.Sleep(CmdGapMs);   // 等仪器把响应放进缓冲区
            try
            {
                return this.ReadLine().Trim();
            }
            catch (TimeoutException)
            {
                return "";
            }
        }

        /// <summary>
        /// 带独立超时的查询，用于回读校验，避免无效指令让 120s 超时拖死流程
        /// </summary>
        private string Query(string cmd, int timeoutMs)
        {
            int old = this.ReadTimeout;
            try
            {
                this.ReadTimeout = timeoutMs;
                return Query(cmd);
            }
            catch (TimeoutException)
            {
                return "";
            }
            finally
            {
                this.ReadTimeout = old;
            }
        }

        private void SendCmd(string cmd)
        {
            this.DiscardInBuffer();
            this.WriteLine(cmd);
            System.Threading.Thread.Sleep(CmdGapMs);   // 等仪器处理完，避免队列积压
            this.DiscardInBuffer();                    // 清掉设置命令可能产生的回显
        }

        private static string SafeStaName(string fileName)
        {
            string safeName = (fileName ?? "").Trim();
            if (safeName.Length == 0)
                safeName = "TH9130_PROJ";
            if (!safeName.EndsWith(".sta", StringComparison.OrdinalIgnoreCase))
                safeName += ".sta";
            return safeName;
        }

        /// <summary>
        /// 0=失败后继续，1=失败后重测，2=失败立即停止。
        /// 只在启动时设置一次（FinishStartup），测试过程不再触碰。
        /// </summary>
        private bool SetAfterFailStop()
        {
            try
            {
                SendCmd("SYST:MEA:AFTERFAIL 2");
                string value = Query("SYST:MEA:AFTERFAIL?", 1000);
                bool ok = value.Trim() == "2";
                mylib.utility_func.callbackdebuginfo(
                    $"[th9130] afterfail={value} (2=stop on fail) set={ok}");
                return ok;
            }
            catch (Exception ex)
            {
                mylib.utility_func.callbackdebuginfo($"[th9130] set AFTERFAIL error: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 0=手动，1=外部，2=总线。FUNC:START 必须在总线模式下才有效。
        /// 只在启动时设置一次（FinishStartup），测试过程不再触碰。
        /// </summary>
        private bool SetBusTrigger()
        {
            try
            {
                SendCmd("SYST:MEA:TRGMODE 2");
                string value = Query("SYST:MEA:TRGMODE?", 1000);
                bool ok = value.Trim() == "2";
                mylib.utility_func.callbackdebuginfo(
                    $"[th9130] trigmode={value} (2=bus) set={ok}");
                return ok;
            }
            catch (Exception ex)
            {
                mylib.utility_func.callbackdebuginfo($"[th9130] set TRGMODE error: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 触发信号只在 TEST 显示页面有效。加载 .sta 后页面可能是 SETUP，
        /// 必须重试到回读为 TEST 为止。
        /// </summary>
        private bool EnsureTestPage()
        {
            for (int i = 0; i < 5; i++)
            {
                try
                {
                    SendCmd("DISP:PAGE TEST");
                    string page = Query("DISP:PAGE?", 1000);
                    mylib.utility_func.callbackdebuginfo($"[th9130] display page={page} (try {i + 1})");
                    if (page.Trim().Equals("TEST", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                catch (Exception ex)
                {
                    mylib.utility_func.callbackdebuginfo($"[th9130] set TEST page error: {ex.Message}");
                }
                Thread.Sleep(300);
            }
            return false;
        }

        /// <summary>
        /// 0=普通，1=重复，2=循环，3=单步，4=击穿。
        /// 软件固定为单步模式（3）：FUNC:START &lt;n&gt; 只测指定步骤。
        /// 必须在 .sta 加载之后设置，避免被文件中保存的旧模式覆盖。
        /// </summary>
        private bool SetSingleStepMode()
        {
            try
            {
                SendCmd("SYST:MEA:MEAMODE 3");
                string value = Query("SYST:MEA:MEAMODE?", 1000);
                bool ok = value.Trim() == "3";
                mylib.utility_func.callbackdebuginfo($"[th9130] meamode={value} (3=single step) set={ok}");
                return ok;
            }
            catch (Exception ex)
            {
                mylib.utility_func.callbackdebuginfo($"[th9130] set MEAMODE error: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 启动收尾：只在软件启动时调用一次。
        /// 依次完成 FETCh:AUTO ON → AFTERFAIL 2 → TRGMODE 2 → MEAMODE 3 → *STOP 清锁存 → DISP:PAGE TEST。
        /// 显示页面切换放最后：触发信号只在 TEST 页面有效。
        /// 之后各测试函数只做 FUNC:START 和结果收集，不再做任何设置或回读校验。
        /// </summary>
        public bool FinishStartup()
        {
            try
            {
                // 打开测量结果自动回传，测试启动后逐步骤返回
                SendCmd("FETCh:AUTO ON");
                Thread.Sleep(50);

                // 失败即停、总线触发、单步模式：启动时设置一次
                if (!SetAfterFailStop()) return false;
                if (!SetBusTrigger()) return false;
                if (!SetSingleStepMode()) return false;

                // AFTERFAIL=2 时上次 FAIL 会锁存；启动时清一次锁存。
                this.DiscardInBuffer();
                this.WriteLine("*STOP");
                Thread.Sleep(CmdGapMs);
                mylib.utility_func.callbackdebuginfo("[th9130] *STOP at startup");

                // 最后切到测量页面并确认，触发信号只在此页面有效
                if (!EnsureTestPage())
                {
                    mylib.utility_func.callbackdebuginfo("[th9130] cannot switch to TEST page at startup");
                    return false;
                }

                mylib.utility_func.callbackdebuginfo("[th9130] finish startup OK, page=TEST, meamode=3");
                return true;
            }
            catch (Exception ex)
            {
                mylib.utility_func.callbackdebuginfo($"[th9130] finish startup error: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 尝试加载仪器内部已保存的 .sta 配置。
        /// 返回 true 表示文档存在且加载成功；ERROR/超时/步骤数不符均返回 false，
        /// 调用方再走逐条配置 + MMEM:SAVE 流程。
        /// </summary>
        public bool LoadSavedConfig(string fileName, int expectedSteps = 0)
        {
            try
            {
                string safeName = SafeStaName(fileName);
                string ret = Query($"MMEM:LOAD {safeName}", 3000) ?? "";

                // 手册写 ERROR，但实机 Ver1.69 找不到文件会返回 "This file does not exist!"
                // 只认明确的 OK，避免把错误响应当成加载成功。
                bool ok = ret.IndexOf("OK", StringComparison.OrdinalIgnoreCase) >= 0
                       && ret.IndexOf("ERROR", StringComparison.OrdinalIgnoreCase) < 0
                       && ret.IndexOf("does not exist", StringComparison.OrdinalIgnoreCase) < 0;
                if (!ok)
                {
                    mylib.utility_func.callbackdebuginfo($"[th9130] load {safeName}: {ret}");
                    return false;
                }

                // .sta 只保存步骤数据；系统设置统一由 FinishStartup() 在启动时处理
                if (expectedSteps > 0)
                {
                    int count = GetStepCount();
                    if (count != expectedSteps)
                    {
                        mylib.utility_func.callbackdebuginfo(
                            $"[th9130] {safeName} loaded but step count {count} != {expectedSteps}");
                        return false;
                    }
                }

                mylib.utility_func.callbackdebuginfo($"[th9130] load {safeName}: OK");
                return true;
            }
            catch (Exception ex)
            {
                mylib.utility_func.callbackdebuginfo($"[th9130] load saved config error: {ex.Message}");
                return false;
            }
        }

        public int GetStepCount()
        {
            try
            {
                string r = Query("FUNC:SOUR:STEP?", 1000);
                int count;
                if (int.TryParse(r.Trim(), out count))
                    return count;
                return -1;
            }
            catch
            {
                return -1;
            }
        }

        /// <summary>
        /// 删除指定步骤：实机有效写法是 STEP &lt;n&gt;:DEL（空格，不是下划线）
        /// </summary>
        public void DeleteStep(int stepNum)
        {
            SendCmd($"FUNC:SOUR:STEP {stepNum}:DEL");
            Thread.Sleep(80);
        }

        /// <summary>
        /// 在末尾插入新步骤：实机有效写法是 STEP &lt;n&gt;:INS（空格）
        /// </summary>
        public void InsertStep(int stepNum)
        {
            SendCmd($"FUNC:SOUR:STEP {stepNum}:INS");
            Thread.Sleep(80);
        }

        /// <summary>
        /// 清空步骤：仪器至少保留 1 步，只能删到剩 1 步
        /// </summary>
        public bool ClearAllSteps()
        {
            try
            {
                int count = GetStepCount();
                if (count < 0) return false;
                for (int i = count; i > 1; i--)
                {
                    DeleteStep(i);
                    int remain = GetStepCount();
                    if (remain >= i) return false;   // 删除未生效
                }
                return GetStepCount() == 1;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 把步骤数对齐到 target（已验证流程）：
        /// 不足则从末尾 STEP (n+1):INS 追加，多余则从末尾 STEP n:DEL 删除。
        /// </summary>
        private bool EnsureStepCount(int target)
        {
            if (target < 1) return false;

            int current = GetStepCount();
            if (current < 0) return false;

            while (current < target)
            {
                InsertStep(current + 1);
                int next = GetStepCount();
                if (next <= current)
                {
                    mylib.utility_func.callbackdebuginfo($"[th9130] insert step {current + 1} failed");
                    return false;
                }
                current = next;
            }

            while (current > target)
            {
                DeleteStep(current);
                int next = GetStepCount();
                if (next >= current)
                {
                    mylib.utility_func.callbackdebuginfo($"[th9130] delete step {current} failed");
                    return false;
                }
                current = next;
            }

            return true;
        }

        /// <summary>
        /// 从配置字典加载所有步骤（按 step1~stepN 顺序）。
        /// 命令形如 FUNC:SOUR:STEP &lt;n&gt;:&lt;参数&gt;，例如
        ///   FUNC:SOUR:STEP 1:PRJ OSC
        ///   FUNC:SOUR:STEP 1:OSC:OPEN 50
        /// </summary>
        public bool LoadConfigFromDictionary(Dictionary<string, string> stepConfigs, string saveFileName = "", bool verify = false)
        {
            try
            {
                if (stepConfigs == null || stepConfigs.Count == 0)
                    return false;

                var sortedSteps = new SortedDictionary<int, string>();
                foreach (var kv in stepConfigs)
                {
                    string key = kv.Key.ToLower().Trim();
                    if (!key.StartsWith("step")) continue;
                    int stepNum;
                    if (int.TryParse(key.Substring(4), out stepNum))
                        sortedSteps[stepNum] = kv.Value;
                }

                if (sortedSteps.Count == 0) return false;

                // 1. 对齐步骤数（不要试图删到 0，仪器不允许）
                if (!EnsureStepCount(sortedSteps.Count))
                {
                    mylib.utility_func.callbackdebuginfo("[th9130] EnsureStepCount failed");
                    return false;
                }

                // 2. 逐步设置 PRJ 与各参数；系统设置统一由 FinishStartup() 在启动时处理
                foreach (var kv in sortedSteps)
                {
                    int stepNum = kv.Key;
                    string[] paramPairs = kv.Value.Split(new char[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
                    foreach (string param in paramPairs)
                    {
                        string p = param.Trim();
                        if (string.IsNullOrEmpty(p)) continue;
                        SendCmd($"FUNC:SOUR:STEP {stepNum}:{p}");
                    }
                    mylib.utility_func.callbackdebuginfo($"[th9130] step {stepNum} set: {kv.Value}");
                }

                // 3. 回读校验：默认关闭（30+ 次查询约 7.5s，拖慢启动）；
                //    仅在显式要求时执行，只记录差异不影响配置结果
                if (verify)
                    VerifyConfig(sortedSteps);

                // 4. 可选保存到仪器内部
                if (!string.IsNullOrEmpty(saveFileName))
                {
                    try
                    {
                        string safeName = SafeStaName(saveFileName);
                        string ret = Query($"MMEM:SAVE {safeName}", 2000);
                        mylib.utility_func.callbackdebuginfo($"[th9130] save {safeName}: {ret}");
                    }
                    catch (Exception ex)
                    {
                        mylib.utility_func.callbackdebuginfo($"[th9130] save warning: {ex.Message}");
                    }
                }

                mylib.utility_func.callbackdebuginfo($"[th9130] config done, {sortedSteps.Count} steps");
                return true;
            }
            catch (Exception ex)
            {
                mylib.utility_func.callbackdebuginfo($"[th9130] LoadConfigFromDictionary error: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 逐项回读校验，差异写到调试日志。
        /// 注意：参数设为 0（关闭）时仪器可能返回 "closed"。
        /// </summary>
        private void VerifyConfig(SortedDictionary<int, string> sortedSteps)
        {
            foreach (var kv in sortedSteps)
            {
                int n = kv.Key;
                string[] pairs = kv.Value.Split(new char[] { ';' }, StringSplitOptions.RemoveEmptyEntries);

                string expectedPrj = "";
                foreach (string raw in pairs)
                {
                    string p = raw.Trim();
                    if (p.StartsWith("PRJ ", StringComparison.OrdinalIgnoreCase))
                        expectedPrj = p.Substring(4).Trim();
                }
                if (!string.IsNullOrEmpty(expectedPrj))
                {
                    string got = Query($"FUNC:SOUR:STEP {n}:PRJ?", 1000);
                    if (!got.Contains(expectedPrj))
                        mylib.utility_func.callbackdebuginfo($"[th9130] verify step{n} PRJ expect {expectedPrj}, got {got}");
                }

                foreach (string raw in pairs)
                {
                    string p = raw.Trim();
                    if (p.StartsWith("PRJ ", StringComparison.OrdinalIgnoreCase)) continue;
                    int sp = p.IndexOf(' ');
                    if (sp <= 0) continue;
                    string key = p.Substring(0, sp).Trim();
                    string expected = p.Substring(sp + 1).Trim();
                    string got = Query($"FUNC:SOUR:STEP {n}:{key}?", 1000);
                    if (!SameValue(got, expected))
                        mylib.utility_func.callbackdebuginfo($"[th9130] verify step{n} {key} expect {expected}, got {got}");
                }
            }
        }

        private static bool SameValue(string got, string expected)
        {
            string g = got.Trim();
            if (string.Equals(g, "closed", StringComparison.OrdinalIgnoreCase))
            {
                double e;
                return double.TryParse(expected, out e) && Math.Abs(e) < 1e-9;
            }
            double gv, ev;
            if (double.TryParse(g, out gv) && double.TryParse(expected, out ev))
                return Math.Abs(gv - ev) < 1e-3;
            return string.Equals(g, expected, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 启动全部步骤测试：只做触发动作，不做任何设置或回读校验。
        /// 触发模式、失败后动作、显示页面已在启动时 FinishStartup() 设好。
        /// *STOP 是触发前的状态复位（不是配置检查）：上次测试结束后仪器停在结果态，
        /// FAIL 还会锁存，不复位则 FUNC:START 被忽略、FETCh? 只读到上次结果。
        /// 每个产品测一次但一个进程会连续测多个，所以每次触发前都要复位。
        /// </summary>
        public int StartTest()
        {
            try
            {
                // 复位到可触发的准备态，清掉上次 FAIL 锁存和残留结果
                this.DiscardInBuffer();
                this.WriteLine("*STOP");
                Thread.Sleep(CmdGapMs);
                this.DiscardInBuffer();

                // 实机 Ver1.69：从非测试态恢复后，第一次 START 只进入测试准备态，
                // 第二次 START 才真正触发；测试进行中仪器会忽略重复触发，所以连发是安全的。
                this.WriteLine("FUNC:START");
                Thread.Sleep(300);
                this.DiscardInBuffer();
                this.WriteLine("FUNC:START");
                mylib.utility_func.callbackdebuginfo("[th9130] *STOP + FUNC:START x2 sent");
                return 1;
            }
            catch
            {
                return -1;
            }
        }

        /// <summary>
        /// 启动指定单步测试（单步模式 MEAMODE=3）。
        /// 手册：FUNC:START &lt;n&gt; 在单步模式中一次即启动指定步骤。
        /// 实机验证：连发两次会把正在推送的数据截断，且第二次 START 会把测试重置回 step 1，
        /// 导致取不到目标步骤终态（step2 NG 的根因）。因此这里只发一次，START 之后绝不清缓冲。
        /// 只做触发，不做任何回读校验。
        /// </summary>
        public int StartStep(int stepNum)
        {
            try
            {
                if (stepNum < 1) return -1;

                // 复位到可触发的准备态，清掉上次 FAIL 锁存和残留结果。
                // 两次 DiscardInBuffer 都在 START 之前；START 发出后不再碰缓冲区。
                this.DiscardInBuffer();
                this.WriteLine("*STOP");
                Thread.Sleep(CmdGapMs);
                this.DiscardInBuffer();

                // 【关键修复】*STOP 会把显示页面从 TEST 切到 SYST，而 FUNC:START 触发
                // 只在 TEST 页面有效。实机验证(2026-12-11)：SYST 页下发 FUNC:START
                // 必得 "step 1:OSC,0.000e+00,No test"（3/3），TEST 页则正常启动(3/3)。
                // 偶发故障即 *STOP 后页面尚未回到 TEST 就触发所致。故触发前强制回 TEST 并回读确认。
                if (!this.EnsureTestPage())
                {
                    mylib.utility_func.callbackdebuginfo($"[th9130] start_step: cannot ensure TEST page before FUNC:START {stepNum}");
                    return -1;
                }

                // 单步模式：一次 FUNC:START <n> 即触发指定步骤
                this.WriteLine($"FUNC:START {stepNum}");
                mylib.utility_func.callbackdebuginfo($"[th9130] *STOP + TEST-page-confirmed + FUNC:START {stepNum} sent (single)");
                return 1;
            }
            catch
            {
                return -1;
            }
        }

        public int StopTest()
        {
            try
            {
                this.DiscardInBuffer();
                this.WriteLine("*STOP");
                return 1;
            }
            catch
            {
                return -1;
            }
        }

        /// <summary>
        /// 读取测试结果：逐行接收，直到收满 expectedSteps 步或读超时。
        /// onlyStep &gt; 0 时只接受该步骤号的终态（单步模式用），忽略 FETCh? 回带的其它步骤锁存结果。
        /// 返回格式："STEP 1:OSC ...; STEP 2:IR ...; ..."
        /// </summary>
        public string GetResult(int expectedSteps = 0, int onlyStep = 0)
        {
            int oldTimeout = this.ReadTimeout;
            int waitTimeout = Math.Min(oldTimeout, 10000);
            DateTime started = DateTime.Now;

            mylib.utility_func.callbackdebuginfo(
                $"[th9130] GetResult begin: expected={expectedSteps}, onlyStep={onlyStep}, timeout={waitTimeout}ms");

            try
            {
                var sb = new StringBuilder();
                var finalByStep = new Dictionary<int, string>();
                DateTime deadline = started.AddMilliseconds(waitTimeout);
                DateTime lastFetch = started;
                int rawLogged = 0;
                bool failed = false;

                while (DateTime.Now < deadline)
                {
                    // 始终短超时：实时数据停止后 2 秒就补发 FETCh? 取终态，整体最多等 10 秒
                    this.ReadTimeout = 1000;

                    string line;
                    try
                    {
                        line = this.ReadLine();
                    }
                    catch (TimeoutException)
                    {
                        // AFTERFAIL=2 时失败即停，测试可能 1 秒内就结束。
                        // START 后 2 秒就开始取，之后每秒一次；测试中取到 Testing/No test 会忽略，
                        // 不会中断测试，拿到 PASS/FAIL 立即返回。
                        if ((DateTime.Now - started).TotalSeconds >= 2
                            && (DateTime.Now - lastFetch).TotalMilliseconds >= 1000)
                        {
                            try
                            {
                                this.WriteLine("FETCh?");
                                lastFetch = DateTime.Now;
                                mylib.utility_func.callbackdebuginfo("[th9130] sent FETCh? for final results");
                            }
                            catch (Exception ex)
                            {
                                mylib.utility_func.callbackdebuginfo($"[th9130] FETCh? send error: {ex.Message}");
                            }
                        }
                        continue;
                    }
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    if (rawLogged++ < 10)
                        mylib.utility_func.callbackdebuginfo($"[th9130] raw: {line}");

                    // 实机在触发模式不对时会回这个提示，直接失败，不要继续等 45 秒
                    if (line.IndexOf("Change trigmode", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        mylib.utility_func.callbackdebuginfo("[th9130] Change trigmode! - FUNC:START rejected");
                        return "trigmode_error";
                    }

                    // FETCh? 可能一行返回多步，按 ';' 拆开逐段处理
                    string[] segments = line.Split(';');
                    foreach (string rawSeg in segments)
                    {
                        string seg = rawSeg.Trim();
                        if (seg.Length == 0) continue;

                        Match m = Regex.Match(seg, @"^\s*step\s*(\d+)\s*:", RegexOptions.IgnoreCase);
                        if (!m.Success) continue;

                        int stepNum;
                        if (!int.TryParse(m.Groups[1].Value, out stepNum)) continue;

                        // 单步模式：只接受目标步骤的终态，忽略 FETCh? 回带的其它步骤锁存结果
                        if (onlyStep > 0 && stepNum != onlyStep) continue;

                        string status = seg;
                        int lastComma = seg.LastIndexOf(',');
                        if (lastComma >= 0 && lastComma < seg.Length - 1)
                            status = seg.Substring(lastComma + 1).Trim();

                        bool isFinal = status.IndexOf("PASS", StringComparison.OrdinalIgnoreCase) >= 0
                                    || status.IndexOf("FAIL", StringComparison.OrdinalIgnoreCase) >= 0;

                        // Ver1.69 会连续回传 step N:...,Testing; 实时值，不能把它当最终结论
                        if (!isFinal) continue;

                        if (!finalByStep.ContainsKey(stepNum))
                        {
                            finalByStep[stepNum] = status;
                            // 结果字符串按用户要求不用逗号，改成空格分隔
                            sb.Append(seg.Replace(',', ' '));
                            sb.Append(";");
                            mylib.utility_func.callbackdebuginfo($"[th9130] final step {stepNum}: {status}");
                        }

                        // AFTERFAIL=2 时一 FAIL 就停，后续步骤不会有终态，立刻返回
                        if (status.IndexOf("FAIL", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            failed = true;
                            break;
                        }
                    }

                    if (failed) break;
                    if (expectedSteps > 0 && finalByStep.Count >= expectedSteps)
                        break;
                }

                string result = sb.ToString();
                mylib.utility_func.callbackdebuginfo(
                    $"[th9130] GetResult end: finals={finalByStep.Count}, elapsed={(int)(DateTime.Now - started).TotalMilliseconds}ms");
                mylib.utility_func.callbackdebuginfo($"[th9130] result: {result}");
                return result;
            }
            catch (Exception ex)
            {
                mylib.utility_func.callbackdebuginfo($"[th9130] GetResult error: {ex.Message}");
                return "comm err";
            }
            finally
            {
                this.ReadTimeout = oldTimeout;
            }
        }

        /// <summary>
        /// 解析结果，返回每步的 PASS/FAIL 状态
        /// </summary>
        public Dictionary<int, string> ParseResult(string result)
        {
            var dict = new Dictionary<int, string>();
            if (string.IsNullOrEmpty(result) || result == "comm err")
                return dict;

            string[] steps = result.Split(new char[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string step in steps)
            {
                string s = step.Trim();
                int colonIdx = s.IndexOf(':');
                if (colonIdx <= 0) continue;

                string stepPart = s.Substring(0, colonIdx).Trim();
                string rest = s.Substring(colonIdx + 1).Trim();

                if (!stepPart.StartsWith("STEP", StringComparison.OrdinalIgnoreCase)) continue;
                string numStr = stepPart.Substring(4).Trim();
                int stepNum;
                if (!int.TryParse(numStr, out stepNum)) continue;

                string status = "";

                // 优先兼容旧的逗号格式：step 1:OSC,3.430e-11,Openline fail;
                int lastComma = rest.LastIndexOf(',');
                if (lastComma >= 0 && lastComma < rest.Length - 1)
                {
                    status = rest.Substring(lastComma + 1).Trim().ToUpper();
                }
                else
                {
                    // 新格式已去掉逗号：step 1:OSC 3.430e-11 Openline fail;
                    // 用末尾的 PASS/FAIL 关键词识别状态
                    Match sm = Regex.Match(
                        rest,
                        @"(PASS|OPENLINE\s+FAIL|SHORT\s+FAIL|GB\s+R\s+HIGH\s+FAIL|HIGH\s+FAIL|LOW\s+FAIL|FAIL)\s*$",
                        RegexOptions.IgnoreCase);
                    if (sm.Success)
                        status = sm.Value.Trim().ToUpper();
                }

                if (status.Length > 0)
                    dict[stepNum] = status;
            }
            return dict;
        }

        public string GetIDN()
        {
            try
            {
                return Query("*IDN?", 2000);
            }
            catch
            {
                return "";
            }
        }

        ~hipot_tonghui9130()
        {
            if (this.IsOpen)
            {
                try { this.Close(); } catch { }
            }
        }
    }
}
