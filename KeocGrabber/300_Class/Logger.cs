/*
 *******************************************************************************
 * 해당 소스는 현장 유지 보수 외에 다른 목적의 사용을 금합니다.
 * - 주식회사 태루 -
 *******************************************************************************
 */
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace KeocGrabber
{
    class Logger
    {
        Queue<Tuple<string, string, string, bool>> m_queLog = new Queue<Tuple<string, string, string, bool>>();

        Mutex m_mutexQue = new Mutex();
        Thread m_threadLogger = null;

        string m_strLogPath = "./LOG/";


        public void fn_Init(string strLogPath = "./LOG/")
        {
            m_strLogPath = strLogPath;
            m_threadLogger = new Thread(new ThreadStart(THREAD_LOGGER));
            m_threadLogger.Start();
        }

        public void fn_Final()
        {
            if (m_threadLogger != null && m_threadLogger.IsAlive)
            {
                Stopwatch sw = new Stopwatch();
                sw.Start();
                while(m_queLog.Count != 0)
                {
                    Thread.Sleep(100);
                    if (sw.ElapsedMilliseconds >= 3000) break;
                }
                m_threadLogger.Abort();
            }
        }

        public void fn_PushMsg(string strMsg, string declaringtype, string method, bool bError = false)
        {
            m_mutexQue.WaitOne();
            m_queLog.Enqueue(new Tuple<string,string,string,bool>(strMsg, declaringtype, method, bError));
            m_mutexQue.ReleaseMutex();
        }

        private Tuple<string, string, string, bool> fn_PopMsg()
        {
            Tuple<string, string, string, bool> strMsg = null;
            if (m_queLog.Count > 0)
            {
                if (m_mutexQue.WaitOne(1000))
                {
                    strMsg = m_queLog.Dequeue();
                    m_mutexQue.ReleaseMutex();
                }
            }

            return strMsg;
        }

        private void fn_WriteFile(string strMsg, string declaringtype, string method, bool bError)
        {
            DateTime now = DateTime.Now;
            //string strPath = $"{m_strLogPath}/{now:yyyy-MM-dd}/";
            string strPath = $"{m_strLogPath}/{now:yyyy}/{now:MM}/{now:dd}/"; // 240714 현장 요청 내용 반영. - 최중권 선임
            string strName = "";

            if (bError)
            {
                strName = $"Error.{G.SYSTEM.LogExt}";
                if (!G.SYSTEM.CallStack) // Call Stack이 켜져있을때 2중 추가 방지.
                {
                    strMsg = strMsg.Insert(strMsg.Length, $",{declaringtype},{method}"); // error는 stacktrace를 적음.
                }
            }
            else
                strName = $"{fn_GetFileName(declaringtype)}.{G.SYSTEM.LogExt}";


            // 시각 칸(yyyy-MM-dd HH:mm:ss.fff) 뒤에 밀리초만 따로 한 칸 더 넣는다.
            // 파일에는 원래 ms까지 기록되지만, 엑셀로 열면 시각 칸을 날짜/시간으로 바꾸면서 ms를 숨겨 보이지 않았다.
            strMsg = fn_InsertMsColumn(strMsg);

            Directory.CreateDirectory(strPath);
            try
            {
//                 using (var sw = new StreamWriter($"{strPath}{strName}", true, Encoding.UTF8))
//                 {
//                     sw.WriteLine(strMsg);
//                     sw.Flush();
//                 }

                using (var fs = File.Open($"{strPath}{strName}", FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                {
                    strMsg = strMsg.Insert(strMsg.Length, "\r\n");
                    var bytes = Encoding.Default.GetBytes(strMsg);
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush();
                }
            }
            catch(Exception ex)
            {
                Console.WriteLine(ex.Message);
            }
        }
        private static string fn_InsertMsColumn(string strMsg)
        {
            // "2026-12-30 10:00:00.123,..." → "2026-12-30 10:00:00.123,123,..."
            if (strMsg != null && strMsg.Length > 24 && strMsg[19] == '.' && strMsg[23] == ',')
                return strMsg.Insert(23, "," + strMsg.Substring(20, 3));
            return strMsg;
        }

        // G, ImageManager
        private string fn_GetFileName(string declaringtype)
        {
            string strFileName = "";

            switch(declaringtype)
            {
                case "GiGABoard"        : strFileName = "GiGABoard"; break;
                // TCPIPClient 줄은 Trace.csv로 보낸다. Communication.csv는 통신 로그(CommLog: 모든 송수신 메시지와
                // 통신 이벤트) 전용 파일이 됐고, TCPIPClient의 접속/끊김 등도 그쪽에 이벤트로 함께 남는다.
                case "TCPIPClient"      : strFileName = "Trace"; break;
                case "GrabberManager"   :
                case "LightManager"     :
                case "VieworksCamera"   :
                case "DiskManager"      :
                case "G"                :
                default                 : strFileName = "Trace"; break;
            }


            return strFileName;
        }


        private void THREAD_LOGGER()
        {
            Tuple<string, string, string, bool> strMsg = null;
            while(true)
            {
                strMsg = fn_PopMsg();

                if (strMsg != null)     fn_WriteFile(strMsg.Item1, strMsg.Item2, strMsg.Item3, strMsg.Item4);
                else                    Thread.Sleep(100);
            }
        }
    }
}
