using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace Si_Formation
{
    public sealed partial class Formations
    {
        private sealed class LayoutContext
        {
            internal Settings Settings;
            internal Team Team;
            internal Vector3 Origin;
            internal float Scale,Pitch; internal bool GroundedAir;
            internal Dictionary<Unit,Vector3> Points=new Dictionary<Unit,Vector3>();
            internal readonly Dictionary<Unit,float> AirOffsets=new Dictionary<Unit,float>();
            internal readonly HashSet<Unit> RejectedAir=new HashSet<Unit>();
        }
        private static LayoutContext activeLayout;
        private static bool FormationEligible(Unit u)=>u&&!u.IsDestroyed&&u.AIControlled&&!u.PlayerControlled&&!u.ControlledBy&&!u.InCompartment&&!(u.Driver&&u.Driver.ControlledBy)&&u.CanMove&&u.OrderAgent&&u.AIAgent&&u.AIAgent.AgentPathfinding&&u.AIAgent.AgentPathfinding.PathfindingSeeker;
        private static float Radius(Unit u)=>Mathf.Max(.5f,u.PhysicalRadius);
        private static float FactionScale(Team team,Settings settings)=>team&&(team.name=="Team_Alien"||team.TeamShortName=="Alien")?settings.AlienSpread/100f:1;
        private static Vector3 FormationOrigin(IReadOnlyList<Unit> units,bool queued)
        {
            Vector3 total=Vector3.zero;
            foreach(var unit in units)
            {
                Vector3 point=unit.transform.position;
                var orders=unit.OrderAgent.Orders;
                if(queued&&orders.Count>0)
                {
                    var previous=orders[orders.Count-1];
                    if(previous is Silica.AI.AIMoveOrder||previous is Silica.AI.AIReverseOrder)
                    {
                        point=previous.GetPosition();
                        if(waypointOrders.TryGetValue(previous,out var member)&&member.Id==previous.Id&&!member.Removed)
                            point=member.Barrier.Anchor;
                    }
                }
                total+=point;
            }
            return total/units.Count;
        }
        private static float Pitch(Unit unit,float largest,Settings settings,float scale)
        {
            float radius=Radius(unit),influenced=Mathf.Lerp(radius,largest,settings.SizeInfluence/100f);
            return Mathf.Max(radius*2+.5f,Mathf.Max(radius*2+.5f,(influenced+2)*scale)*AlienCellMultiplier(unit));
        }
        private static Dictionary<Unit,Vector3> GridSlots(List<Unit> source,Vector3 anchor,Vector3 direction,Settings settings,float scale,out float pitch)
        {
            var result=new Dictionary<Unit,Vector3>();pitch=0;
            if(source.Count==0)return result;
            direction.y=0;if(direction.sqrMagnitude<.001f)direction=Vector3.forward;direction.Normalize();
            Vector3 right=Vector3.Cross(Vector3.up,direction);
            var aircraft=source.Where(IsFormationAir).ToList();
            var units=source.Where(u=>!IsFormationAir(u)).OrderByDescending(u=>Vector3.Dot(u.transform.position,direction)).ToList();
            if(units.Count==0)
            {
                AddAirFormationSlots(aircraft,result,anchor,direction,settings,scale);
                pitch=AirFormationPitch(aircraft);return result;
            }
            float largest=units.Max(Radius);
            int rows=Mathf.Max(1,Mathf.RoundToInt(Mathf.Sqrt(units.Count/1.8f))),columns=Mathf.CeilToInt((float)units.Count/rows);
            float depth=0,previousDepth=0;
            for(int start=0;start<units.Count;start+=columns)
            {
                var row=units.Skip(start).Take(columns).OrderBy(u=>Vector3.Dot(u.transform.position,right)).ToArray();
                var widths=row.Select(u=>Pitch(u,largest,settings,scale)).ToArray();
                float rowDepth=widths.Max(),width=widths.Sum(),x=-width*.5f;
                if(start>0)depth+=(previousDepth+rowDepth)*.5f;
                for(int i=0;i<row.Length;i++)
                {
                    x+=widths[i]*.5f;
                    Vector3 desired=anchor+right*x-direction*depth;
                    if(TerrainProjection.TryProject(row[i],desired,out var projected))result[row[i]]=projected;
                    x+=widths[i]*.5f;
                }
                pitch+=width;previousDepth=rowDepth;
            }
            pitch/=units.Count;
            AddAirFormationSlots(aircraft,result,anchor,direction,settings,scale);
            return result;
        }
        private void InstallSpacing()
        {
            HarmonyInstance.Patch(AccessTools.Method(typeof(StrategyMode),"IssueFormationOrder"),prefix:new HarmonyMethod(typeof(Formations),nameof(PlaceFormationUnit)));
            HarmonyInstance.Patch(AccessTools.Method(typeof(Silica.LineFormation),"BuildSlots"),postfix:new HarmonyMethod(typeof(Formations),nameof(ScaleLineSlots)));
        }
        private static bool PlaceFormationUnit(BaseGameObject obj,ref Vector3 worldPosition,ref bool __result)
        {
            if(!Active||!Game.GetIsServer()||!(obj is Unit unit))return true;
            if(activeLayout!=null&&activeLayout.RejectedAir.Contains(unit)){__result=false;return false;}
            if(activeCohesion!=null&&activeCohesion.Skip==null&&activeCohesion.LocalPoints!=null&&activeCohesion.LocalPoints.TryGetValue(unit,out var local))
            {worldPosition=local;return true;}
            if(activeLayout!=null&&activeLayout.Points.TryGetValue(unit,out var point))worldPosition=point;
            return true;
        }
        private static void ScaleLineSlots(List<Unit> units,Vector3 start,Vector3 end,List<Vector3> slotsOut,ref float spacing,bool __result)
        {
            if(!Active||!Game.GetIsServer()||activeLayout==null)return;
            if(activeCohesion!=null&&activeCohesion.DestinationLocal&&activeCohesion.LocalPoints!=null)
            {
                var alienAir=units.Where(unit=>IsFormationAir(unit)&&IsAlienTeam(unit.Team)).ToList();
                if(alienAir.Count>0&&__result)
                {
                    Vector3 dragAxis=end-start;dragAxis.y=0;
                    AddAirFormationSlots(alienAir,activeCohesion.LocalPoints,(start+end)*.5f,
                        Vector3.Cross(dragAxis,Vector3.up),activeLayout.Settings,activeLayout.Scale,dragAxis.magnitude);
                }
                return;
            }
            var context=activeLayout;
            bool separateAir=units.Any(IsFormationAir);
            if(!__result)
            {
                if(activeCohesion!=null)
                {
                    activeCohesion.Anchor=start;
                    Vector3 heading=start-activeCohesion.Origin;heading.y=0;
                    activeCohesion.Heading=heading.sqrMagnitude<.001f?Vector3.forward:heading.normalized;
                    activeCohesion.Drag=false;activeCohesion.Reform=true;activeCohesion.Turned=false;
                }
                var eligible=units.Where(FormationEligible).ToList();
                if(eligible.Count==0)return;
                // Native rejects short/degenerate drag lines and dispatches its grid
                // around start. Supply keyed separated-grid overrides for that same
                // fallback without changing the native result, list or slot count.
                context.Points=GridSlots(eligible,start,start-context.Origin,context.Settings,context.Scale,out var fallbackPitch);
                if(fallbackPitch>0){spacing=fallbackPitch;context.Pitch=fallbackPitch;}
                return;
            }
            var groundUnits=separateAir?units.Where(u=>!IsFormationAir(u)).ToList():units;
            var groundSlots=separateAir?units.Select((unit,index)=>new{unit,index}).Where(item=>!IsFormationAir(item.unit)&&item.index<slotsOut.Count)
                .Select(item=>slotsOut[item.index]).ToList():slotsOut;
            var points=SilicaFormationShared.CommanderLineLayout.Repack(groundUnits,groundSlots,start,end,context.Scale,context.Settings.SizeInfluence,
                (unit,desired)=>FormationEligible(unit)&&TerrainProjection.TryProject(unit,desired,out var point)?(Vector3?)point:null,out var pitch,separateAir,AlienCellMultiplier);
            foreach(var item in points)context.Points[item.Key]=item.Value;
            if(separateAir)
            {
                Vector3 axis=end-start;axis.y=0;
                var aircraft=units.Where(IsFormationAir).ToList();
                AddAirFormationSlots(aircraft,context.Points,(start+end)*.5f,Vector3.Cross(axis,Vector3.up),context.Settings,context.Scale,axis.magnitude);
                // BuildSlots sorted this native list. Preserve that list and its count;
                // only replace matching indices so native dispatch still orders every unit.
                for(int i=0;i<units.Count&&i<slotsOut.Count;i++)
                    if(context.Points.TryGetValue(units[i],out var point))slotsOut[i]=point;
                if(groundUnits.Count==0)pitch=AirFormationPitch(aircraft);
            }
            if(pitch>0){spacing=pitch;context.Pitch=pitch;}
        }
        private static void TuningCommand(Player p,string args,string command)
        {
            if(!ready||!Game.GetIsServer()||!p)return;
            var settings=ServerSettings;string value=Argument(args);
            if(value!=""&&value!="status")
            {
                if(!DemandAdmin(p))return;
                {
                    int minimum=command=="fpsallowance"?1:0;
                    if(!int.TryParse(value,NumberStyles.Integer,CultureInfo.InvariantCulture,out int percent)||percent<minimum||percent>100)
                    {Reply(p,"/"+command+" <"+minimum+"..100> | status");return;}
                    switch(command)
                    {
                        case "dragspace":settings.DragSpacing=percent;break;
                        case "sizeinfluence":settings.SizeInfluence=percent;break;
                        case "alienspread":settings.AlienSpread=percent;break;
                        case "fpsspace":settings.FpsSpacing=percent;break;
                        case "fpsdistance":settings.FpsDistance=percent;break;
                        case "fpsallowance":settings.FpsAllowance=percent;break;
                    }
                    if(!SaveSettings(p))return;
                }
            }
            int current=command=="dragspace"?settings.DragSpacing:command=="sizeinfluence"?settings.SizeInfluence:command=="alienspread"?settings.AlienSpread:command=="fpsdistance"?settings.FpsDistance:command=="fpsallowance"?settings.FpsAllowance:settings.FpsSpacing;
            Reply(p,command+": "+current+(command=="fpsallowance"?"m":"%")+"; new placements only.");
        }
    }
}
