/*
 *******************************************************************************
 * 해당 소스는 현장 유지 보수 외에 다른 목적의 사용을 금합니다.
 * - 주식회사 태루 -
 *******************************************************************************
 */
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace KeocGrabber
{
    class LightManager
    {
        VitLight mc_VitLight = new VitLight();
        DawooLight mc_DawooLight = new DawooLight();

        public int TopLightCount { get { return mc_DawooLight.CtrlCount; } }
        // 조명 시리얼 큐에 남은 명령 수(진단용)
        public int PendingCount { get { return mc_DawooLight.PendingCount + mc_VitLight.PendingCount; } }
        public int Light_CTRL_CH_Count = 2;

        // ── 구성별 조명 대수 ────────────────────────────────────────────────────
        // 상부(DAWOO) 컨트롤러 = 카메라 대수만큼, 하부(VIT) 컨트롤러 = 카메라 3대 이상일 때 1대.
        //   2캠 → 2대 (상부 2)            ← 기존 현장 구성과 동일
        //   4캠 → 5대 (상부 4 + 하부 1)   ← 기존 현장 구성과 동일
        //   1캠 → 1대 / 3캠 → 4대         ← 위 규칙을 그대로 일반화한 값
        // 상태 판정(this[index])에서 하부는 컨트롤러 1대로 계산한다.
        // CtrlCount가 아니라 CamCount를 쓰는 이유: 조명 Init 전에도 호출되기 때문.
        public bool UseBottomLight { get { return G.SYSTEM.CamCount > 2; } }
        public int LightCount { get { return G.SYSTEM.CamCount + (UseBottomLight ? 1 : 0); } }

        // 하부(VIT) 조명 채널 수. 레시피의 LightBot1~4에 대응.
        public const int BOTTOM_LIGHT_CH_COUNT = 4;

        public bool this[int index] 
        { 
            get 
            {
                if (index < mc_DawooLight.CtrlCount)
                    return mc_DawooLight[index];
                else
                    return mc_VitLight.IsConnected;
            }
        }

        public LightManager()
        {

        }

        public bool fn_IsConnected(int index)
        {
            if (index < 4)
                return mc_DawooLight[index];
            else
                return mc_VitLight.IsConnected;
        }

        public void fn_Init()
        {
            mc_DawooLight.fn_InitPort();
            if (UseBottomLight)
            {
                mc_VitLight.fn_InitPort();
                Light_CTRL_CH_Count = 11;
            }
        }

        public void fn_Final()
        {
            mc_VitLight.fn_FinalPort();
            mc_DawooLight.fn_FinalPort();
        }

        // ON/OFF 로그는 컨트롤러별로 찍지 않고 여기서 한 번에 남긴다.
        // (하부 VIT가 없는 2캠 구성에서 매 촬상마다 "Vit All ch Light OFF"가 찍히던 것도 없앴다)
        string fn_LightName(int idx)
        {
            return idx < mc_DawooLight.CtrlCount ? $"상부{idx + 1}" : $"하부 VIT ch{idx - mc_DawooLight.CtrlCount + 1}";
        }

        public void fn_LightOnAll()
        {
            for (int i = 0; i < mc_DawooLight.CtrlCount; i++)
            {
                mc_DawooLight.LightOn(i);
            }
            mc_VitLight.LightOn(-1);
            G.WriteLog($"조명 ON : 상부 {mc_DawooLight.CtrlCount}대 + 하부 VIT 전체");
        }
        public void fn_LightOn_VIT()
        {
            mc_VitLight.LightOn(-1);
            G.WriteLog("조명 ON : 하부 VIT 전체");
        }
        public void fn_LightOn_DAWOO()
        {
            for (int i = 0; i < mc_DawooLight.CtrlCount; i++)
            {
                mc_DawooLight.LightOn(i);
            }
            G.WriteLog($"조명 ON : 상부 {mc_DawooLight.CtrlCount}대");
        }

        public void fn_LightOffAll()
        {
            for (int i = 0; i < mc_DawooLight.CtrlCount; i++)//0-3
            {
                mc_DawooLight.LightOff(i);
            }
            mc_VitLight.LightOff(-1);//4,5, 6, 7, 8,9
            G.WriteLog($"조명 OFF : 상부 {mc_DawooLight.CtrlCount}대{(UseBottomLight ? " + 하부 VIT 전체" : "")}");
        }


        //CJk. 상부cam 촬상 시 하부 light 간섭으로 인한 function 생성. 
        public void fn_Vit_ON()
        {
            mc_VitLight.LightOn(8 - mc_DawooLight.CtrlCount);
            mc_VitLight.LightOn(9 - mc_DawooLight.CtrlCount);
            G.WriteLog($"조명 ON : 하부 VIT ch{9 - mc_DawooLight.CtrlCount}, ch{10 - mc_DawooLight.CtrlCount} (마지막 카메라 첫 프레임)");
        }

        public void fn_LightOn(int idx)
        {
            if (idx >= 0 && idx < Light_CTRL_CH_Count)
            {
                if (idx < mc_DawooLight.CtrlCount)
                {
                    mc_DawooLight.LightOn(idx);
                }
                else
                {
                    mc_VitLight.LightOn(idx - mc_DawooLight.CtrlCount);
                }
                G.WriteLog($"조명 ON : {fn_LightName(idx)}");
            }
        }

        public void fn_LightOff(int idx)
        {
            if (idx >= 0 && idx < Light_CTRL_CH_Count)
            {
                if (idx < mc_DawooLight.CtrlCount)
                {
                    mc_DawooLight.LightOff(idx);
                }
                else
                {
                    mc_VitLight.LightOff(idx - mc_DawooLight.CtrlCount);
                }
                G.WriteLog($"조명 OFF : {fn_LightName(idx)}");
            }
        }

        public void fn_SetLightValue(int idx, int value)
        {
            if (idx >= 0 && idx < Light_CTRL_CH_Count)
            {
                if (idx < mc_DawooLight.CtrlCount)
                {
                    mc_DawooLight.SetLightValue(idx, value);
                }
                else
                {
                    mc_VitLight.SetLightValue(idx - mc_DawooLight.CtrlCount + 1, value);
                }
            }
        }

        public int? fn_GetLightValue(int idx)
        {
            int? nRtn = 0;
            if (idx >= 0 && idx < Light_CTRL_CH_Count)
            {
                if (idx < mc_DawooLight.CtrlCount)
                {
                    nRtn = mc_DawooLight.GetLightValue(idx, 0);
                }
                else
                {
                    nRtn = mc_VitLight.GetLightValue(idx - mc_DawooLight.CtrlCount + 1);
                }
            }

            return nRtn;
        }

        public bool fn_IsLightOn(int idx)
        {
            bool bRet = false;
            if (idx >= 0 && idx < Light_CTRL_CH_Count)
            {
                if (idx < mc_DawooLight.CtrlCount)
                {
                    bRet = mc_DawooLight.IsLightOn(idx);
                }
                else
                {
                    bRet = mc_VitLight.IsLightOn(idx - mc_DawooLight.CtrlCount);
                }
            }

            return bRet;
        }

        public bool fn_GetOnOff(int idx)
        {
            bool bRet = false;
            if (idx >= 0 && idx < Light_CTRL_CH_Count)
            {
                if (idx < mc_DawooLight.CtrlCount)
                {
                    mc_DawooLight.GetLightOnOff(idx);
                }
                else
                {
                    mc_VitLight.GetLightOnOff();
                }
            }

            return bRet;
        }
    }
}
