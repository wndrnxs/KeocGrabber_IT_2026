/*
 *******************************************************************************
 * 해당 소스는 현장 유지 보수 외에 다른 목적의 사용을 금합니다.
 * - 주식회사 태루 -
 *******************************************************************************
 */
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace KeocGrabber
{
    /// <summary>
    /// Javas 통신 로그. 주고받은 메시지와 통신 이벤트(접속/끊김/지연)를
    /// LOG/yyyy/MM/dd/Communication.csv에 남긴다(예전 Comm_yyyyMMdd.csv와 기존 Communication.csv를 합친 파일).
    ///
    /// 호출 측은 메모리 큐에 넣기만 하고(잠금·UI·디스크를 기다리지 않음) 파일 기록은 백그라운드 스레드가 한다.
    /// 그래서 송신 잠금 안이나 하트비트 스레드에서 불러도 통신이 멈추지 않는다.
    /// 큐가 가득 차면(디스크 이상 등) 기록을 버리고 개수만 남긴다(통신 우선).
    ///
    /// 양: 하트비트(송신+응답)가 1.5초마다 2줄 → 하루 약 11만 줄, 약 10MB.
    /// ImageGrabber.xml의 CommLogHeartbeat=false로 하트비트 줄만 뺄 수 있다.
    /// 보관: MaintenanceDays(기본 30일)가 지난 날짜 폴더의 Communication.csv는 자동 삭제.
    /// </summary>
    static class CommLog
    {
        struct Item
        {
            public DateTime Time;
            public string Server;
            public string Dir;
            public string Detail;
            public string Msg;
        }

        const int MAX_QUEUE = 50000;
        const int FLUSH_INTERVAL_MS = 200;
        const string FILE_NAME = "Communication.csv";

        static readonly ConcurrentQueue<Item> s_que = new ConcurrentQueue<Item>();
        static int s_nQueued = 0;
        static int s_nDropped = 0;
        static Thread s_thread = null;
        static volatile bool s_bRun = false;
        static readonly object s_lockFlush = new object();
        static DateTime s_dtLastCleanup = DateTime.MinValue;

        public static void Start()
        {
            if (s_bRun) return;
            s_bRun = true;
            s_thread = new Thread(ThreadProc) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "CommLog" };
            s_thread.Start();
        }

        public static void Stop()
        {
            if (!s_bRun) return;
            s_bRun = false;
            try { s_thread?.Join(2000); } catch { }
            Flush();
        }

        /// <summary>받은 메시지. strDetail에는 비고(예: 수신 후 처리 시간)를 넣는다.</summary>
        public static void Recv(string server, string msg, string strDetail = "")
        {
            if (!fn_ShouldLog(msg)) return;
            Enqueue(server, "RECV", strDetail, msg);
        }

        /// <summary>보낸 메시지. strDetail에는 송신에 걸린 시간 등을 넣는다.</summary>
        public static void Send(string server, string msg, string strDetail = "")
        {
            if (!fn_ShouldLog(msg)) return;
            Enqueue(server, "SEND", strDetail, msg);
        }

        /// <summary>통신 이벤트(접속, 끊김, 지연, CHECK 처리 시간 등).</summary>
        public static void Event(string server, string msg)
        {
            Enqueue(server, "EVENT", "", msg);
        }

        static bool fn_ShouldLog(string msg)
        {
            if (G.SYSTEM.CommLogHeartbeat) return true;
            return msg == null || msg.IndexOf(".STATUS", StringComparison.Ordinal) < 0;
        }

        static void Enqueue(string server, string dir, string detail, string msg)
        {
            if (!s_bRun) return;
            if (Interlocked.Increment(ref s_nQueued) > MAX_QUEUE)
            {
                Interlocked.Decrement(ref s_nQueued);
                Interlocked.Increment(ref s_nDropped);
                return;
            }
            s_que.Enqueue(new Item { Time = DateTime.Now, Server = server, Dir = dir, Detail = detail, Msg = msg });
        }

        static void ThreadProc()
        {
            while (s_bRun)
            {
                Thread.Sleep(FLUSH_INTERVAL_MS);
                Flush();

                // 하루 한 번 오래된 파일 정리(통신 로그와 진단 로그만, 메인 로그는 건드리지 않음).
                if ((DateTime.Now - s_dtLastCleanup).TotalHours >= 24)
                {
                    s_dtLastCleanup = DateTime.Now;
                    LogFileRetention.fn_DeleteOldInDateFolder(FILE_NAME);
                    // 예전 버전이 만든 파일(통합 전 이름)도 같은 기준으로 정리한다.
                    LogFileRetention.fn_DeleteOld("Comm_", ".csv");
                    LogFileRetention.fn_DeleteOld("GrabDiag_", ".csv");
                }
            }
        }

        static void Flush()
        {
            lock (s_lockFlush) fn_FlushCore();
        }

        static StreamWriter fn_GetWriter(DateTime t, StreamWriter sw, ref string strOpenPath)
        {
            string strPath = Path.Combine(G.SYSTEM.LogPath, $"{t:yyyy}", $"{t:MM}", $"{t:dd}", FILE_NAME);
            if (sw != null && strPath == strOpenPath) return sw;
            sw?.Dispose();
            Directory.CreateDirectory(Path.GetDirectoryName(strPath));
            // 머리글 확인은 파일(날짜)마다 한 번만 한다(매 기록마다 파일을 읽지 않도록).
            // 예전 형식(메인 로그 형식)의 Communication.csv가 이미 있는 날에는 머리글이 없으므로 한 번 넣는다.
            bool bNeedHeader = false;
            if (strPath != s_strHeaderCheckedPath)
            {
                bNeedHeader = !File.Exists(strPath) || !fn_HasHeader(strPath);
                s_strHeaderCheckedPath = strPath;
            }
            var fs = new FileStream(strPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            var swNew = new StreamWriter(fs, new UTF8Encoding(true));
            if (bNeedHeader) swNew.WriteLine(HEADER);
            strOpenPath = strPath;
            return swNew;
        }

        const string HEADER = "Time,ms,Server,Dir,Detail,Message";
        static string s_strHeaderCheckedPath = null;

        static bool fn_HasHeader(string strPath)
        {
            try
            {
                using (var fs = new FileStream(strPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var sr = new StreamReader(fs, Encoding.UTF8, true))
                {
                    string strLine;
                    while ((strLine = sr.ReadLine()) != null)
                        if (strLine == HEADER) return true;
                }
            }
            catch { }
            return false;
        }

        static string fn_Csv(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            // 프로토콜 제어문자(STX/ETX), 패딩(\0), 줄바꿈은 지우고, 쉼표가 있어도 칸이 밀리지 않게 따옴표로 감싼다.
            var sb = new StringBuilder(s.Length);
            foreach (char c in s) if (c >= 0x20) sb.Append(c);
            s = sb.ToString();
            return "\"" + s.Replace("\"", "\"\"") + "\"";
        }

        static void fn_FlushCore()
        {
            if (s_que.IsEmpty && Volatile.Read(ref s_nDropped) == 0) return;
            StreamWriter sw = null;
            string strOpenPath = null;
            try
            {
                Item it;
                // 쓰기에 성공한 뒤에 큐에서 뺀다 → 파일이 잠겨 있으면(예: 엑셀로 열어 둠) 다음 주기에 다시 시도
                while (s_que.TryPeek(out it))
                {
                    sw = fn_GetWriter(it.Time, sw, ref strOpenPath);
                    // 엑셀이 시각 칸의 ms를 숨기므로 ms를 따로 한 칸 더 남긴다.
                    sw.WriteLine($"{it.Time:yyyy-MM-dd HH:mm:ss.fff},{it.Time:fff},{it.Server},{it.Dir},{fn_Csv(it.Detail)},{fn_Csv(it.Msg)}");
                    s_que.TryDequeue(out it);
                    Interlocked.Decrement(ref s_nQueued);
                }
                if (Volatile.Read(ref s_nDropped) > 0)
                {
                    DateTime now = DateTime.Now;
                    sw = fn_GetWriter(now, sw, ref strOpenPath);
                    int nDropped = Interlocked.Exchange(ref s_nDropped, 0);
                    sw.WriteLine($"{now:yyyy-MM-dd HH:mm:ss.fff},{now:fff},,LOG_DROPPED,,\"{nDropped}건 기록 못 함 (큐 가득 참)\"");
                }
            }
            catch { /* 로그 실패가 통신에 영향을 주면 안 된다. 남은 항목은 다음 주기에 다시 시도 */ }
            finally
            {
                try { sw?.Dispose(); } catch { }
            }
        }
    }

    /// <summary>
    /// 날짜가 파일 이름에 들어간 로그(접두어yyyyMMdd.확장자) 중 MaintenanceDays가 지난 것을 지운다.
    /// LOG 폴더 아래(yyyy/MM/dd 구조)에서 이름 규칙이 정확히 맞는 파일만 지우므로 다른 파일은 건드리지 않는다.
    /// </summary>
    static class LogFileRetention
    {
        /// <summary>LOG/yyyy/MM/dd/파일이름 중 폴더 날짜가 MaintenanceDays를 지난 것을 지운다(날짜 폴더 안의 그 이름만).</summary>
        public static void fn_DeleteOldInDateFolder(string strFileName)
        {
            try
            {
                int nDays = G.SYSTEM.MaintenanceDays;
                if (nDays <= 0) return;
                string strRoot = G.SYSTEM.LogPath;
                if (!Directory.Exists(strRoot)) return;

                DateTime dtLimit = DateTime.Today.AddDays(-nDays);
                foreach (string strFile in Directory.EnumerateFiles(strRoot, strFileName, SearchOption.AllDirectories))
                {
                    DirectoryInfo dd = Directory.GetParent(strFile);
                    DirectoryInfo mm = dd?.Parent;
                    DirectoryInfo yy = mm?.Parent;
                    if (yy == null) continue;
                    DateTime dt;
                    if (!DateTime.TryParseExact($"{yy.Name}{mm.Name}{dd.Name}", "yyyyMMdd",
                                                CultureInfo.InvariantCulture, DateTimeStyles.None, out dt)) continue;
                    if (dt >= dtLimit) continue;
                    try { File.Delete(strFile); } catch { }
                }
            }
            catch { }
        }

        public static void fn_DeleteOld(string strPrefix, string strExt)
        {
            try
            {
                int nDays = G.SYSTEM.MaintenanceDays;
                if (nDays <= 0) return;
                string strRoot = G.SYSTEM.LogPath;
                if (!Directory.Exists(strRoot)) return;

                DateTime dtLimit = DateTime.Today.AddDays(-nDays);
                foreach (string strFile in Directory.EnumerateFiles(strRoot, strPrefix + "*" + strExt, SearchOption.AllDirectories))
                {
                    string strName = Path.GetFileNameWithoutExtension(strFile);
                    if (strName.Length != strPrefix.Length + 8) continue;
                    DateTime dt;
                    if (!DateTime.TryParseExact(strName.Substring(strPrefix.Length), "yyyyMMdd",
                                                CultureInfo.InvariantCulture, DateTimeStyles.None, out dt)) continue;
                    if (dt >= dtLimit) continue;
                    try { File.Delete(strFile); } catch { }
                }
            }
            catch { }
        }
    }
}
