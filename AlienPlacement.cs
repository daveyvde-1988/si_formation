using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using MelonLoader;
using Silica.AI;
using SilicaAdminMod;
using UnityEngine;

namespace Si_Formation
{
    public sealed partial class Formations
    {
        private static string AlienPlacementGroup=>CohesionFactionGroup(true);
        private const int DefaultCrabSpacing=300,DefaultShockerSpacing=85;
        private static int CrabSpacing=DefaultCrabSpacing,ShockerSpacing=DefaultShockerSpacing;
        private static MelonPreferences_Entry<int> crabSpacingPreference,shockerSpacingPreference;
        private sealed class AirHeightOrder {internal Unit Unit;internal uint Id;internal float Offset;}
        private sealed class AirHeightState {internal float Original,Assigned;}
        private static readonly Dictionary<AIOrder,AirHeightOrder> airHeightOrders=new Dictionary<AIOrder,AirHeightOrder>();
        private static readonly Dictionary<Unit,AirHeightState> airHeights=new Dictionary<Unit,AirHeightState>();
        private static float nextAirHeightPrune;
        private void InstallAlienPlacement()
        {
            crabSpacingPreference=serverPreferences.CreateEntry("CrabSpacing",DefaultCrabSpacing,description:"Crab/Horned Crab commander spacing as percent of usual spacing, 10..400; physical clearance retained.");
            shockerSpacingPreference=serverPreferences.CreateEntry("ShockerSpacing",DefaultShockerSpacing,description:"Shocker commander spacing as percent of usual spacing, 10..400; physical clearance retained.");
            CrabSpacing=Mathf.Clamp(crabSpacingPreference.Value,10,400);
            ShockerSpacing=Mathf.Clamp(shockerSpacingPreference.Value,10,400);
            foreach(string name in new[]{"crabspace","shockerspace"})
            {
                if(AdminMethods.FindAdminCommandFromString(name)!=null)throw new InvalidOperationException("Command already registered: "+name);
                string command=name;
                AdminMethods.RegisterAdminCommand(command,(p,a)=>AlienSpacingCommand(p,a,command),Power.Generic,"Alien type spacing, 10..400 percent or status.");
            }
            HarmonyInstance.Patch(AccessTools.Method(typeof(AIOrderProcessor),"IssueOrder"),postfix:new HarmonyMethod(typeof(Formations),nameof(CaptureAirHeight)));
            HarmonyInstance.Patch(AccessTools.Method(typeof(AIMoveOrder),"Execute"),prefix:new HarmonyMethod(typeof(Formations),nameof(ExecuteAirHeight)));
        }
        private static void AlienSpacingCommand(Player player,string args,string command)
        {
            if(!DemandAdmin(player))return;
            string text=Argument(args);
            bool crab=command=="crabspace";
            if(text!=""&&text!="status")
            {
                if(!int.TryParse(text,out int value)||value<10||value>400){Reply(player,"/"+command+" <10..400> | status");return;}
                if(crab){CrabSpacing=value;crabSpacingPreference.Value=value;}
                else{ShockerSpacing=value;shockerSpacingPreference.Value=value;}
                SaveSettings(player);
            }
            Reply(player,(crab?"Crab/Horned Crab":"Shocker")+" spacing: "+(crab?CrabSpacing:ShockerSpacing)+"% of usual spacing; physical clearance retained.");
        }
        private static float AlienCellMultiplier(Unit unit)
        {
            if(!unit||!unit.ObjectInfo||!IsAlienTeam(unit.Team))return 1;
            string name=unit.ObjectInfo.name;
            if(name.IndexOf("Crab",StringComparison.OrdinalIgnoreCase)>=0)return CrabSpacing/100f;
            return name.IndexOf("Shocker",StringComparison.OrdinalIgnoreCase)>=0?ShockerSpacing/100f:1;
        }
        private static void CaptureAirHeight(AIOrderProcessor __instance,bool __result)
        {
            if(!Active||!Game.GetIsServer()||!__result||!(__instance.Owner is Unit unit))return;
            var orders=__instance.Orders;
            if(orders.Count==0)return;
            var order=orders[orders.Count-1];
            if(order is AIMoveOrder&&activeLayout!=null&&activeLayout.AirOffsets.TryGetValue(unit,out float offset))
                airHeightOrders[order]=new AirHeightOrder{Unit=unit,Id=order.Id,Offset=offset};
            else if(orders.Count==1)RestoreAirHeight(unit);
        }
        private static void ExecuteAirHeight(AIMoveOrder __instance)
        {
            if(!Active||!Game.GetIsServer()||!airHeightOrders.TryGetValue(__instance,out var entry)||entry.Id!=__instance.Id)return;
            var unit=entry.Unit;
            if(!FormationEligible(unit)||!IsFormationAir(unit))return;
            var path=unit.AIAgent.AgentPathfinding;
            if(!airHeights.TryGetValue(unit,out var state))airHeights[unit]=state=new AirHeightState{Original=path.FlyPreferredHeight};
            state.Assigned=state.Original+entry.Offset;
            path.FlyPreferredHeight=state.Assigned;
        }
        private static void RestoreAirHeight(Unit unit)
        {
            if(!airHeights.TryGetValue(unit,out var state))return;
            if(unit&&unit.AIAgent&&unit.AIAgent.AgentPathfinding)
            {
                var path=unit.AIAgent.AgentPathfinding;
                if(Mathf.Abs(path.FlyPreferredHeight-state.Assigned)<.01f)path.FlyPreferredHeight=state.Original;
            }
            airHeights.Remove(unit);
        }
        private static void TickAirHeights()
        {
            if(Time.time<nextAirHeightPrune)return;nextAirHeightPrune=Time.time+.5f;
            foreach(var item in airHeightOrders.ToArray())
                if(!item.Value.Unit||!item.Value.Unit.OrderAgent||item.Key.Id!=item.Value.Id||!item.Value.Unit.OrderAgent.Orders.Contains(item.Key))airHeightOrders.Remove(item.Key);
            foreach(var unit in airHeights.Keys.ToArray())
                if(!FormationEligible(unit)||!IsFormationAir(unit)||unit.OrderAgent.Orders.Count>0&&!airHeightOrders.ContainsKey(unit.OrderAgent.Orders[0]))RestoreAirHeight(unit);
        }
        private static void ClearAirHeights()
        {
            foreach(var unit in airHeights.Keys.ToArray())RestoreAirHeight(unit);
            airHeightOrders.Clear();nextAirHeightPrune=0;
        }
    }
}
