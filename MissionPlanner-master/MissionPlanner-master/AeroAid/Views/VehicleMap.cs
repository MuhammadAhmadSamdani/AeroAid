using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using GMap.NET;
using GMap.NET.MapProviders;
using GMap.NET.WindowsForms;
using MissionPlanner.AeroAid.Branding;
using MissionPlanner.AeroAid.Telemetry;

namespace MissionPlanner.AeroAid.Views
{
    /// <summary>Lightweight map using the same provider/cache as Mission Planner's Flight Data map.</summary>
    public class VehicleMap : GMapControl
    {
        private readonly GMapOverlay overlay = new GMapOverlay("aeroaid-vehicle");
        private readonly VehicleMarker marker = new VehicleMarker(new PointLatLng(0, 0));
        private readonly GMapOverlay deliveryOverlay = new GMapOverlay("aeroaid-delivery");
        private bool centeredOnce;

        public VehicleMap()
        {
            try
            {
                MapProvider = GCSViews.FlightData.mymap?.MapProvider ?? GMapProviders.GoogleSatelliteMap;
            }
            catch (Exception)
            {
                MapProvider = GMapProviders.GoogleSatelliteMap;
            }

            MinZoom = 2;
            MaxZoom = 22;
            Zoom = 3;
            DragButton = MouseButtons.Left;
            ShowCenter = false;
            CanDragMap = true;
            MarkersEnabled = true;
            BackColor = BrandingManager.Palette.Background;
            marker.IsVisible = false;
            overlay.Markers.Add(marker);
            Overlays.Add(deliveryOverlay);
            Overlays.Add(overlay);
            DeliveryMapMarkers.Changed += OnDeliveryMarkersChanged;
            OnDeliveryMarkersChanged();
        }

        protected override void Dispose(bool disposing)
        {
            DeliveryMapMarkers.Changed -= OnDeliveryMarkersChanged;
            base.Dispose(disposing);
        }

        private void OnDeliveryMarkersChanged()
        {
            DeliveryMapMarkers.Fill(deliveryOverlay);
            Invalidate();
        }

        /// <summary>Centres the map on a point (e.g. a delivery destination).</summary>
        public void ShowPoint(double lat, double lng, int zoom = 17)
        {
            FollowVehicle = false;
            Zoom = zoom;
            Position = new PointLatLng(lat, lng);
            centeredOnce = true;
            Invalidate();
        }

        /// <summary>When true the map keeps the vehicle centred.</summary>
        public bool FollowVehicle { get; set; } = true;

        public void UpdateVehicle(TelemetrySnapshot t)
        {
            if (!t.HasHeartbeat || !t.HasPosition)
            {
                if (marker.IsVisible)
                {
                    marker.IsVisible = false;
                    Invalidate();
                }

                return;
            }

            var pos = new PointLatLng(t.Lat, t.Lng);
            marker.Position = pos;
            marker.Heading = (float)t.Heading;
            marker.Armed = t.Armed;
            marker.IsVisible = true;
            if (!centeredOnce)
            {
                Zoom = 17;
                Position = pos;
                centeredOnce = true;
            }
            else if (FollowVehicle)
            {
                Position = pos;
            }

            Invalidate();
        }

        private class VehicleMarker : GMapMarker
        {
            private static readonly PointF[] Arrow =
            {
                new PointF(0, -16), new PointF(11, 12), new PointF(0, 6), new PointF(-11, 12)
            };

            public float Heading;
            public bool Armed;

            public VehicleMarker(PointLatLng p) : base(p)
            {
                Size = new Size(32, 32);
                Offset = new Point(0, 0);
            }

            public override void OnRender(IGraphics g)
            {
                if (Math.Abs(LocalPosition.X) > 100000 || Math.Abs(LocalPosition.Y) > 100000)
                    return;
                var old = g.Transform;
                g.TranslateTransform(LocalPosition.X, LocalPosition.Y);
                g.RotateTransform(Heading - Overlay.Control.Bearing);
                var p = BrandingManager.Palette;
                using (var halo = new SolidBrush(Color.FromArgb(70, Armed ? p.StatusCritical : p.Accent)))
                    g.FillEllipse(halo, -20, -20, 40, 40);
                using (var b = new SolidBrush(p.Accent))
                    g.FillPolygon(b, Arrow);
                using (var pen = new Pen(p.Background, 2f))
                    g.DrawPolygon(pen, Arrow);
                g.Transform = old;
            }
        }
    }

    /// <summary>A delivery destination shown on the AeroAid maps and on Mission Planner's Flight Data map.</summary>
    public sealed class DeliveryDestination
    {
        public string Id;
        public double Lat;
        public double Lng;
        public string Label;
        public bool Highlight;
        public double AccuracyM;
    }

    /// <summary>Delivery destinations currently displayed (UI thread only).</summary>
    public static class DeliveryMapMarkers
    {
        private static List<DeliveryDestination> current = new List<DeliveryDestination>();
        private static GMapOverlay flightDataOverlay;

        public static event Action Changed;

        public static IReadOnlyList<DeliveryDestination> Current => current;

        public static void Set(IEnumerable<DeliveryDestination> list)
        {
            var next = (list ?? Enumerable.Empty<DeliveryDestination>()).ToList();
            if (next.Count == current.Count && next.Zip(current, (a, b) =>
                    a.Id == b.Id && a.Label == b.Label && a.Highlight == b.Highlight).All(x => x))
                return;
            current = next;
            UpdateFlightDataMap();
            Changed?.Invoke();
        }

        public static void Fill(GMapOverlay o)
        {
            o.Markers.Clear();
            foreach (var d in current)
                o.Markers.Add(new DestinationMarker(d));
        }

        private static void UpdateFlightDataMap()
        {
            try
            {
                var map = GCSViews.FlightData.mymap;
                if (map == null || map.IsDisposed) return;
                if (flightDataOverlay == null)
                {
                    flightDataOverlay = new GMapOverlay("aeroaid-delivery");
                    map.Overlays.Add(flightDataOverlay);
                }

                Fill(flightDataOverlay);
                map.Invalidate();
            }
            catch (Exception)
            {
                // the stock map is optional
            }
        }

        private sealed class DestinationMarker : GMapMarker
        {
            private readonly DeliveryDestination d;

            public DestinationMarker(DeliveryDestination d) : base(new PointLatLng(d.Lat, d.Lng))
            {
                this.d = d;
                Size = new Size(30, 40);
                Offset = new Point(-15, -40);
                ToolTipText = d.Label;
                ToolTipMode = MarkerTooltipMode.OnMouseOver;
            }

            public override void OnRender(IGraphics g)
            {
                if (Math.Abs(LocalPosition.X) > 100000 || Math.Abs(LocalPosition.Y) > 100000)
                    return;
                var p = BrandingManager.Palette;
                var x = LocalPosition.X + 15;
                var y = LocalPosition.Y + 40;
                var fill = d.Highlight ? p.Accent : Color.FromArgb(220, p.Accent);
                using (var halo = new SolidBrush(Color.FromArgb(50, p.Accent)))
                    g.FillEllipse(halo, x - 14, y - 6, 28, 12);
                var pts = new[] { new PointF(x, y), new PointF(x - 11, y - 22), new PointF(x + 11, y - 22) };
                using (var b = new SolidBrush(fill))
                {
                    g.FillEllipse(b, x - 12, y - 38, 24, 24);
                    g.FillPolygon(b, pts);
                }

                using (var c = new SolidBrush(p.Background))
                    g.FillEllipse(c, x - 5, y - 31, 10, 10);
                if (!string.IsNullOrEmpty(d.Label))
                    using (var f = new Font("Segoe UI", 8.5f, FontStyle.Bold))
                    using (var bg = new SolidBrush(Color.FromArgb(200, p.Background)))
                    using (var tb = new SolidBrush(p.Accent))
                    {
                        var sz = g.MeasureString(d.Label, f);
                        g.FillRectangle(bg, x + 14, y - 34, sz.Width + 6, sz.Height + 2);
                        g.DrawString(d.Label, f, tb, x + 17, y - 33);
                    }
            }
        }
    }
}
