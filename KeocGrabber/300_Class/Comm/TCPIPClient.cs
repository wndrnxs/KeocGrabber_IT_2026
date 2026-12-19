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
                            G.WriteLog($"[COMM] {Name} 상대방이 연결을 닫음 (소켓 종료 감지)", true);
                            bRemoteClosedLogged = true;
                        }

                        if (stream.DataAvailable)
                        {
                            byteRead = stream.Read(message, 0, message.Length);

                            int nChars = decoder.GetChars(message, 0, byteRead, chars, 0);
                            strRecvMsg = new string(chars, 0, nChars);

                            //G.WriteLog($"_____Raw Recv Msg : {strRecvMsg.Replace("\n", "")}");
                            // Message Callback
                            m_strMsgBuff += strRecvMsg;
                        }
                        int idx = m_strMsgBuff.IndexOf('\0');
                        if (idx > 0)
                        {
                            strMsg = m_strMsgBuff.Substring(0, idx);
                            m_strMsgBuff = m_strMsgBuff.Substring(idx + 1);

                            // 메시지 처리(예: CHECK의 촬상 준비)가 길면 그동안 Javas 메시지를 읽지 못한다.
                            // CHECK는 ProtocallManager가 따로 응답 지연을 기록하므로 여기서는 뺀다.
                            Stopwatch swProc = Stopwatch.StartNew();
                            delMsgAnaly?.Invoke(strMsg);
                            if (swProc.ElapsedMilliseconds > 1000 && strMsg.IndexOf(".CHECK", StringComparison.Ordinal) < 0)
                                G.WriteLog($"[COMM] {Name} 메시지 처리 {swProc.ElapsedMilliseconds}ms : {strMsg.Trim('\0')}");
                        }
                        else
                        {
                            Thread.Sleep(SLEEP);
                        }

                        // 재연결시 5초 대기.
                        if (nReconnectTime * SLEEP > TIMEOUT)
                        {
                            G.WriteLog($"Heart-Beat Time-Out.[{TIMEOUT} ms] Try Reconnection. ");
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
                            G.WriteLog($"[COMM] {Name} 연결 끊김 : {e.Message}", true);
                        else if (nConnectFail % 20 == 0)
                            G.WriteLog($"[COMM] {Name} 접속 실패 ({nConnectFail + 1}회째) {strIP}:{strPort} : {e.Message}", true);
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
            string strSendLog = null;
            try
            {
                byte[] buffer = new byte[nMaxBufferCount];
                byte[] msg = Encoding.Unicode.GetBytes(strMsg);
                Array.Copy(msg, buffer, msg.Length);

                // 한 번에 하나씩만 송신(메시지 섞임 방지). 대기 시간까지 포함해 잰다.
                Stopwatch swSend = Stopwatch.StartNew();
                lock (m_lockSend)
                {
                    if (stream != null)
                        stream.Write(buffer, 0, buffer.Length);
                }
                swSend.Stop();

                // 하트비트는 1.5초마다라 상세 로그에서도 빼고, 송신이 오래 걸린 경우만 남긴다.
                bool bHeartbeat = strMsg.IndexOf(".STATUS", StringComparison.Ordinal) >= 0;
                if (swSend.ElapsedMilliseconds > 500)
                    strSendLog = $"[COMM] {Name} 송신 지연 {swSend.ElapsedMilliseconds}ms : {strMsg.Trim('\0')}";
                else if (G.SYSTEM.CommDetailLog && !bHeartbeat)
                    strSendLog = $"[SEND] {Name} {strMsg.Trim('\0')}";

                if (m_nSendFailCount > 0)
                {
                    strFailLog = $"[COMM] {Name} 송신 복구 (실패 {m_nSendFailCount}회 후)";
                    m_nSendFailCount = 0;
                }
            }
            catch (Exception ex)
            {
                m_nSendFailCount++;
                if (m_nSendFailCount == 1 || (DateTime.Now - m_dtLastSendFailLog).TotalSeconds >= 60)
                {
                    m_dtLastSendFailLog = DateTime.Now;
                    strFailLog = $"[COMM] {Name} 송신 실패 ({m_nSendFailCount}회째) : {ex.Message}";
                }
            }

            // 로그는 송신 잠금 밖에서 쓴다(G.WriteLog가 UI 스레드를 동기 호출하므로, 잠금 안에서 쓰면
            // UI 스레드가 송신을 기다리는 경우 서로 기다리며 멈출 수 있다).
            if (strSendLog != null) G.WriteLog(strSendLog);
            if (strFailLog != null) G.WriteLog(strFailLog, strFailLog.Contains("실패"));
        }
    }
}
