using System.Collections.Generic;
using MissionPlanner.Utilities;

namespace MissionPlanner.AeroAid.Bridge
{
    /// <summary>
    /// The delivery mission uploaded to the flight controller (standard ArduPilot mission items, so it is visible
    /// and editable in the Mission Planner "Plan" screen like any other mission):
    ///   0 home (overwritten by the vehicle)
    ///   1 TAKEOFF to cruise altitude
    ///   2 WAYPOINT  over the requester at cruise altitude
    ///   3 WAYPOINT  descend to drop altitude and hold (hover) for the hand-over
    ///   4 WAYPOINT  climb back to cruise altitude
    ///   5 RETURN_TO_LAUNCH (lands at home)
    /// </summary>
    public static class DeliveryMission
    {
        public const int SeqTakeoff = 1;
        public const int SeqOutbound = 2;
        public const int SeqDrop = 3;
        public const int SeqClimb = 4;
        public const int SeqRtl = 5;
        public const int Count = 6;

        private const byte FrameGlobal = (byte)MAVLink.MAV_FRAME.GLOBAL;
        private const byte FrameRelative = (byte)MAVLink.MAV_FRAME.GLOBAL_RELATIVE_ALT;

        public static List<Locationwp> Build(double homeLat, double homeLng, double targetLat, double targetLng,
            double cruiseAlt, double dropAlt, int hoverSeconds)
        {
            Locationwp Item(MAVLink.MAV_CMD cmd, double lat, double lng, double alt, float p1 = 0, byte frame = FrameRelative) =>
                new Locationwp { id = (ushort)cmd, lat = lat, lng = lng, alt = (float)alt, p1 = p1, frame = frame };

            return new List<Locationwp>
            {
                Item(MAVLink.MAV_CMD.WAYPOINT, homeLat, homeLng, 0, 0, FrameGlobal),
                Item(MAVLink.MAV_CMD.TAKEOFF, homeLat, homeLng, cruiseAlt),
                Item(MAVLink.MAV_CMD.WAYPOINT, targetLat, targetLng, cruiseAlt),
                Item(MAVLink.MAV_CMD.WAYPOINT, targetLat, targetLng, dropAlt, hoverSeconds),
                Item(MAVLink.MAV_CMD.WAYPOINT, targetLat, targetLng, cruiseAlt),
                Item(MAVLink.MAV_CMD.RETURN_TO_LAUNCH, 0, 0, 0),
            };
        }
    }
}
