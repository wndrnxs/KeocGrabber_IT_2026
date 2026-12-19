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
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace KeocGrabber
{
    internal class TCPIPClient
    {
        Func<string, bool> delMsgAnaly = null;

        public Func<string, bool> MsgAnalyzer { set { delMsgAnaly = value; } }

        TcpClient client = null;
        string strIP;
        string strPort;
        bool bSend = false;
        const int nMaxBufferCount = 1024;
        Thread clientThread = null;
        NetworkStream stream = null;

        bool bIsConnected = false;
        bool bFinalize = false;

        // 로그 표기용 이름(MASTER1/MASTER2). ProtocallManager가 넣어 준다.
        public string Name { get; set; } = "TCP";

        // 송신은 하트비트 스레드, 이미지 전송 스레드, 수신 스레드(ACK), UI(Setup 테스트)가 함께 쓴다.
        // NetworkStream은 동시 Write를 보장하지 않아 메시지가 섞일 수 있으므로 한 번에 하나씩만 보낸다.
        readonly object m_lockSend = new object();
        // 네트워크가 막혀도 송신 스레드(특히 하트비트)가 무한정 멈추지 않도록 송신 시간 제한을 둔다.
        const int SEND_TIMEOUT_MS = 3000;

        // 송신 실패 로그가 하트비트(1.5초)마다 쏟아지지 않도록 첫 실패와 이후 1분마다만 남긴다.
        int m_nSendFailCount = 0;
        DateTime m_dtLastSendFailLog = DateTime.MinValue;

        public bool IsConnected { get { return bIsConnected; } set { bIsConnected = value; } }
        //public bool IsConnected { get { return client != null ? client.Connected : false; } }

        public void fn_Init(string IP, int port)
        {
            strIP = IP;
            strPort = port.ToString();

            //bFinalize = true;
            bSend = true;
            clientThread = new Thread(new ThreadStart(SendAsClient));
            clientThread.IsBackground = true;
            clientThread.Start();

            G.WriteLog($"TCP/IP Init. {strIP}:{strPort}");
        }

        public void fn_Final()
        {
            if (clientThread != null)
            {
                bFinalize = true;
                bSend = false;
                if (!clientThread.Join(3000))
                    clientThread.Abort();

                if (client != null)
                {
                    client.Close();
                    client.Dispose();
                    client = null;
                }
            }
            G.WriteLog($"TCP/IP Final.");
        }
        string m_strMsgBuff = "";

        // 통신 이벤트는 통신 로그 파일(Comm_yyyyMMdd.csv)에 남기고, 운영자가 봐야 하는 것은 메인 로그에도 남긴다.
        private void fn_Event(string strMsg, bool bMainLog, bool bError = false)
        {
            CommLog.Event(Name, strMsg);
            if (bMainLog) G.WriteLog($"[COMM] {Name} {strMsg}", bError);
        }

        private void SendAsClient()
        {
            int nReconnectTime = 0;
            int nConnectFail = 0;
            bool bWasConnected = false;
            const int TIMEOUT = 10000;
            const int SLEEP = 10;
            while (true)
            {
                try
                {
                    if (bFinalize)
                    {
                        throw new Exception("Finalize TCP/IP");
                    }
                    if (client != null)
                    {
                        client.Close();
                        client.Dispose();
                        //return;
                    }
                    client = new TcpClient();
                    //SetKeepAlive(client.Client);
                    
                    client.Connect(IPAddress.Parse(strIP), Convert.ToInt32(strPort));
                    NetworkStream newStream = client.GetStream();
                    newStream.WriteTimeout = SEND_TIMEOUT_MS;
                    lock (m_lockSend) { stream = newStream; }
                    // UTF-16은 한 글자가 2바이트라, 수신이 홀수 바이트로 끊기면 글자가 반으로 잘린다.
                    // Decoder는 남은 반 글자를 기억했다가 다음 수신과 이어 붙인다.
                    Decoder decoder = Encoding.Unicode.GetDecoder();
                    char[] chars = new char[nMaxBufferCount];
                    
                    byte[] message = new byte[nMaxBufferCount];
                    byte[] buff = new byte[nMaxBufferCount];
                    string strMsg;
                    int byteRead;
                    string strRecvMsg;
                    G.WriteLog($"{strIP}:{strPort} [{client.Client.LocalEndPoint}] Connected");
                    fn_Event($"접속 {strIP}:{strPort} [{client.Client.LocalEndPoint}]" + (nConnectFail > 0 ? $" (접속 실패 {nConnectFail}회 후)" : ""), false);
                    if (nConnectFail > 0)
                        G.WriteLog($"[COMM] {Name} 재접속 성공 (접속 실패 {nConnectFail}회 후)");
                    nConnectFail = 0;
                    bWasConnected = true;

                    G.GIGABOARD.fn_LinkCheck();
                    //G.WriteLog($"Node Result ch1 : 0x{G.GIGABOARD.LinkNodeCh1:X} ch2 : 0x{G.GIGABOARD.LinkNodeCh2:X}");

                    nReconnectTime = 0;
                    m_strMsgBuff = "";
                    bool bRemoteClosedLogged = false;
                    while (bSend)
                    {
                        if (!IsConnected)
                        {
                            nReconnectTime++;
                        }

                        // 상대방(Javas)이 연결을 닫았는지. 이 루프는 원래 상대방 종료를 감지하지 못하고
                        // 하트비트 10초 초과로만 재접속한다. 동작은 바꾸지 않고 한 번만 기록한다.
                        if (!bRemoteClosedLogged && client.Client.Poll(0, SelectMode.SelectRead) && client.Client.Available == 0)
                        {
                            fn_Event("상대방이 연결을 닫음 (소켓 종료 감지)", true, true);
                            bRemoteClosedLogged = true;
                        }

                        if (stream.DataAvailable)
                        {
                            byteRead = stream.Read(message, 0, message.Length);

                            int nChars = decoder.GetChars(message, 0, byteRead, chars, 0);
                            strRecvMsg = new string(chars, 0, nChars);

                            // Message Callback
                            m_strMsgBuff += strRecvMsg;
                        }
                        int idx = m_strMsgBuff.IndexOf('\0');
                        // 버퍼 맨 앞이 구분자(\0)면(빈 메시지, 패딩) 지운다. 예전에는 idx == 0을 처리하지 않아
                        // 이런 경우 뒤의 메시지가 영영 처리되지 않고 하트비트 시간 초과(10초) 재접속까지 멈췄다.
                        if (idx == 0)
                        {
                            m_strMsgBuff = m_strMsgBuff.TrimStart('\0');
                            idx = m_strMsgBuff.IndexOf('\0');
                        }
                        if (idx > 0)
                        {
                            strMsg = m_strMsgBuff.Substring(0, idx);
                            m_strMsgBuff = m_strMsgBuff.Substring(idx + 1);

                            // 받은 메시지는 모두 통신 로그 파일에 남긴다(받은 시각 기준).
                            CommLog.Recv(Name, strMsg);

                            // 메시지 처리(예: CHECK의 촬상 준비)가 길면 그동안 Javas 메시지를 읽지 못한다.
                            // CHECK는 ProtocallManager가 단계별 시간을 따로 기록하므로 여기서는 뺀다.
                            Stopwatch swProc = Stopwatch.StartNew();
                            delMsgAnaly?.Invoke(strMsg);
                            if (swProc.ElapsedMilliseconds > 1000 && strMsg.IndexOf(".CHECK", StringComparison.Ordinal) < 0)
                                fn_Event($"메시지 처리 {swProc.ElapsedMilliseconds}ms : {strMsg.Trim('\0')}", true);
                        }
                        else
                        {
                            Thread.Sleep(SLEEP);
                        }

                        // 재연결시 5초 대기.
                        if (nReconnectTime * SLEEP > TIMEOUT)
                        {
                            G.WriteLog($"Heart-Beat Time-Out.[{TIMEOUT} ms] Try Reconnection. ");
                            CommLog.Event(Name, $"하트비트 {TIMEOUT}ms 초과 → 재접속 시도");
                            break;
                        }
                    }
                }
                catch (Exception e)
                {
                    // 예전에는 콘솔에만 찍혀 로그 파일로는 끊김/재접속 실패를 알 수 없었다.
                    // 연결 중 끊긴 경우는 바로, 접속 실패가 반복되는 경우는 첫 회와 이후 20회(약 1분)마다 남긴다.
                    if (!bFinalize)
                    {
                        if (bWasConnected)
                            fn_Event($"연결 끊김 : {e.Message}", true, true);
                        else
                            // 접속 실패는 통신 로그에는 매번, 메인 로그에는 첫 회와 이후 20회(약 1분)마다 남긴다.
                            fn_Event($"접속 실패 ({nConnectFail + 1}회째) {strIP}:{strPort} : {e.Message}", nConnectFail % 20 == 0, true);
                        nConnectFail++;
                    }
                    bWasConnected = false;
                    Thread.Sleep(3000);
                }
                finally
                {
                    lock (m_lockSend)
                    {
                        stream?.Close();
                        stream = null;
                    }
                    client?.Close();
                    bWasConnected = false;
                }
            }
        }

        private void SetKeepAlive(Socket sock)
        {
            sock.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            MemoryStream ms = new MemoryStream(sizeof(uint) * 3);
            ms.Write(BitConverter.GetBytes((int)1), 0, sizeof(int));
            ms.Write(BitConverter.GetBytes((int)2000), 0, sizeof(int));
            ms.Write(BitConverter.GetBytes((int)1000), 0, sizeof(int));
            sock.IOControl(IOControlCode.KeepAliveValues, ms.GetBuffer(), BitConverter.GetBytes(0));
            ms.Close();
        }

        public void SendMessage(string strMsg)
        {
            string strFailLog = null;
            try
            {
                byte[] buffer = new byte[nMaxBufferCount];
                byte[] msg = Encoding.Unicode.GetBytes(strMsg);
                Array.Copy(msg, buffer, msg.Length);

                // 한 번에 하나씩만 송신(메시지 섞임 방지). 대기 시간까지 포함해 잰다.
                Stopwatch swSend = Stopwatch.StartNew();
                bool bSent = false;
                lock (m_lockSend)
                {
                    if (stream != null)
                    {
                        stream.Write(buffer, 0, buffer.Length);
                        bSent = true;
                    }
                }
                swSend.Stop();

                // 보낸 메시지는 모두 통신 로그 파일에 남긴다(Detail = 송신에 걸린 시간, 잠금 대기 포함).
                // 연결 전(stream 없음)이라 실제로 나가지 않은 경우도 구분해 둔다.
                CommLog.Send(Name, strMsg, bSent ? $"{swSend.ElapsedMilliseconds}ms" : "미연결-송신안함");
                if (swSend.ElapsedMilliseconds > 500)
                    fn_Event($"송신 지연 {swSend.ElapsedMilliseconds}ms : {strMsg.Trim('\0')}", true);

                // 실제로 보낸 경우에만 복구로 본다(재접속 중이라 안 보낸 것을 복구로 착각하지 않도록).
                if (bSent && m_nSendFailCount > 0)
                {
                    strFailLog = $"송신 복구 (실패 {m_nSendFailCount}회 후)";
                    m_nSendFailCount = 0;
                }
            }
            catch (Exception ex)
            {
                m_nSendFailCount++;
                // 통신 로그에는 매번, 메인 로그에는 첫 실패와 이후 1분마다만 남긴다.
                CommLog.Event(Name, $"송신 실패 ({m_nSendFailCount}회째) : {ex.Message} : {strMsg.Trim('\0')}");
                if (m_nSendFailCount == 1 || (DateTime.Now - m_dtLastSendFailLog).TotalSeconds >= 60)
                {
                    m_dtLastSendFailLog = DateTime.Now;
                    strFailLog = $"송신 실패 ({m_nSendFailCount}회째) : {ex.Message}";
                }
            }

            // 로그는 송신 잠금 밖에서 쓴다(G.WriteLog가 UI 스레드를 동기 호출하므로, 잠금 안에서 쓰면
            // UI 스레드가 송신을 기다리는 경우 서로 기다리며 멈출 수 있다).
            if (strFailLog != null)
            {
                if (strFailLog.StartsWith("송신 복구")) fn_Event(strFailLog, true);
                else G.WriteLog($"[COMM] {Name} {strFailLog}", true);
            }
        }
    }
}
