using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using VisionSystem.Controls.Geometry;

namespace VisionPlatform.Flow
{
    /// <summary>
    /// 搜索区域的形状。
    /// <para>
    /// 【非矩形区域为什么需要"掩膜"】裁剪出来的图永远是矩形的。圆形区域之外的像素如果不处理，
    /// 算法就会把外面的内容也当成区域内 —— 圆形 ROI 直接退化成一个外接框。所以圆形走
    /// <see cref="SearchRegion.Crop"/> 的 <c>maskOutside</c>：把圆外像素涂成背景均值，
    /// 让逐位置比对类算法"看不见"外面（近似精确，边界可能有轻微伪影，见该方法注释）。
    /// </para>
    /// <para>
    /// 对<b>点过滤类</b>算法（颜色提取）和<b>显示</b>，圆形是<b>精确</b>的（走
    /// <see cref="SearchRegion.ContainsPoint"/> 与 <see cref="SearchRegion.Outline"/>）。
    /// </para>
    /// </summary>
    public enum SearchRegionKind
    {
        /// <summary>轴对齐矩形。</summary>
        Rect = 0,

        /// <summary>旋转矩形（自身角度非 0）。</summary>
        RotatedRect = 1,

        /// <summary>圆形：<c>Rect</c> 是外接框，圆心取中心、半径取 min(宽,高)/2。</summary>
        Circle = 2,
    }

    /// <summary>
    /// <strong>搜索区域的唯一入口</strong>——所有算法要"在整帧的某个子区域里干活"都必须走这里。
    /// <para>
    /// 【统一之前是什么样子】同一件事有三套实现、两套参数命名：
    /// <list type="bullet">
    /// <item><c>RoiX/Y/W/H</c> + <c>CropRoi</c>（真仿射旋正）—— 异常检测、字符识别；</item>
    /// <item><c>RoiX/Y/W/H</c> + <c>ResolveRoi</c>（只取外接框）—— 图像滤波、颜色提取；</item>
    /// <item><c>SearchX/Y/W/H</c> + <c>ApplyRoi</c>（只取外接框）—— 形状匹配、模板匹配。</item>
    /// </list>
    /// 于是"位置修正带旋转时怎么办"每个节点的答案都不一样，现场看到的就是
    /// 「有的框跟着转、有的不转」「同一块 ROI 在两个节点里覆盖的范围不同」。
    /// </para>
    /// <para>
    /// 【统一成什么】<b>读取参数</b>和<b>坐标换算</b>收敛到本类；<b>怎么用</b>由各算法自己决定，
    /// 因为语义本来就不同，硬统一反而错：
    /// <list type="bullet">
    /// <item><see cref="Crop"/>（旋正，可带圆外掩膜）—— 逐位置比对类：异常检测、字符识别、OCR-DL；</item>
    /// <item><see cref="BoundsToFrame"/>（外接框）—— 需要"贴回原图"或内部自带角度搜索的：
    ///   图像滤波、预处理、形状匹配、模板匹配、条码；</item>
    /// <item><see cref="ContainsPoint"/>（精确判定）—— 只做点过滤的：颜色提取。</item>
    /// </list>
    /// </para>
    /// </summary>
    public sealed class SearchRegion
    {
        /// <summary>形状。</summary>
        public SearchRegionKind Kind { get; private set; }

        /// <summary>
        /// 示教坐标下的外接矩形（<b>已减去裁剪偏移，未应用位置修正</b>）。宽或高 ≤ 0 表示"整幅"。
        /// <para>圆形时它是外接框，真实范围由 <see cref="Center"/> 与 <see cref="Radius"/> 决定。</para>
        /// </summary>
        public Rectangle Rect { get; private set; }

        /// <summary>区域自身角度（度，顺时针为正，绕矩形中心）。仅 <see cref="SearchRegionKind.RotatedRect"/> 有效。</summary>
        public double AngleDeg { get; private set; }

        /// <summary>是否"不限制区域"（宽或高 ≤ 0）。</summary>
        public bool IsEmpty { get { return Rect.Width <= 0 || Rect.Height <= 0; } }

        /// <summary>是否圆形。</summary>
        public bool IsCircle { get { return Kind == SearchRegionKind.Circle && !IsEmpty; } }

        /// <summary>圆心（示教坐标）。</summary>
        public PointF Center
        {
            get { return new PointF(Rect.X + Rect.Width / 2f, Rect.Y + Rect.Height / 2f); }
        }

        /// <summary>半径 = min(宽, 高) / 2（保证圆落在矩形内）。</summary>
        public float Radius { get { return Math.Min(Rect.Width, Rect.Height) / 2f; } }

        private SearchRegion() { }

        /// <summary>整幅（不做任何限制）。</summary>
        public static SearchRegion Whole()
        {
            return new SearchRegion { Kind = SearchRegionKind.Rect, Rect = Rectangle.Empty };
        }

        /// <summary>
        /// 从节点参数读取——<strong>所有算法的唯一入口</strong>。
        /// <para>不允许再各自写 <c>node.GetInt("RoiW")</c> / <c>ApplyRoi(..., "SearchW", ...)</c>，
        /// 否则"多一套实现"的老问题会立刻回来。</para>
        /// </summary>
        /// <param name="node">节点。</param>
        /// <param name="offsetX">裁图偏移（流程里是 <c>s.OffsetX</c>）。</param>
        /// <param name="offsetY">裁图偏移。</param>
        /// <param name="useSearchKeys">
        /// 读 <c>SearchX/Y/W/H</c> 而不是 <c>RoiX/Y/W/H</c>。
        /// <para>
        /// 【为什么必须显式指定，不能自动回退】最初写成"Roi* 读不到就回退 Search*"，
        /// 结果原本只读 Roi* 的节点（图像滤波）串读到了别的 key，拿到一个越界矩形，
        /// 贴回整帧时抛"参数无效"。参数名的选择必须由调用方声明，不能靠猜。
        /// 目前只有形状匹配与模板匹配用 Search*（历史命名），其余一律 Roi*。
        /// </para>
        /// </param>
        public static SearchRegion FromNode(FlowNode node, double offsetX, double offsetY,
                                            bool useSearchKeys = false)
        {
            if (node == null) return Whole();

            string px = useSearchKeys ? "Search" : "Roi";
            int x = node.GetInt(px + "X", 0);
            int y = node.GetInt(px + "Y", 0);
            int w = node.GetInt(px + "W", 0);
            int h = node.GetInt(px + "H", 0);
            double ang = node.GetDouble("RoiAngle", 0.0);

            // 形状：0 = 矩形（角度非 0 自动视为旋转矩形），1 = 旋转矩形，2 = 圆形。
            // 键名统一用 RoiShape —— Search* 的老节点没有这个键，取到 0（矩形），行为不变。
            int shape = node.GetInt("RoiShape", 0);

            // 圆形优先用「圆心 + 直径」（参数面板在圆形下只显示这三项）。
            // 兼容：旧方案 / 画布写回的外接框仍然有效 —— 新字段没填时走下面的外接框逻辑。
            if (shape == 2)
            {
                int ccx = node.GetInt("RoiCx", int.MinValue);
                int ccy = node.GetInt("RoiCy", int.MinValue);
                int cdia = node.GetInt("RoiDiameter", 0);
                if (ccx != int.MinValue && ccy != int.MinValue && cdia > 0)
                {
                    int half = cdia / 2;
                    return new SearchRegion
                    {
                        Kind = SearchRegionKind.Circle,
                        Rect = new Rectangle(
                            (int)Math.Round(ccx - offsetX) - half,
                            (int)Math.Round(ccy - offsetY) - half,
                            cdia, cdia),
                        AngleDeg = 0.0
                    };
                }
            }

            // 【必须先判宽高再构造 Rectangle】宽或高为负时 new Rectangle(...) 自己就抛
            // ArgumentException("参数无效")，而且是在调用方 try 之外求值 —— 表现为
            // "节点执行异常（参数无效）"，堆栈里还看不到是谁。
            if (w <= 0 || h <= 0) return Whole();

            SearchRegionKind kind;
            if (shape == 2) kind = SearchRegionKind.Circle;
            else if (shape == 1 || Math.Abs(ang) > 1e-6) kind = SearchRegionKind.RotatedRect;
            else kind = SearchRegionKind.Rect;

            return new SearchRegion
            {
                Kind = kind,
                Rect = new Rectangle((int)Math.Round(x - offsetX), (int)Math.Round(y - offsetY), w, h),
                AngleDeg = ang
            };
        }

        /// <summary>是否需要真仿射：ROI 自身带角度，或位置修正带旋转。</summary>
        public bool NeedsAffine(FlowRunTransform t)
        {
            if (Kind == SearchRegionKind.Circle) return false;   // 圆对旋转不敏感
            return RoiAffineMap.NeedsAffine(t, AngleDeg);
        }

        /// <summary>生效角度（度）= ROI 自身角度 + 位置修正角度。</summary>
        public double EffectiveAngle(FlowRunTransform t)
        {
            if (Kind == SearchRegionKind.Circle) return 0.0;
            return RoiAffineMap.EffectiveAngle(t, AngleDeg);
        }

        /// <summary>
        /// 整帧上的<b>轴对齐外接框</b>（已应用位置修正、已夹到图像内）。
        /// <para>给"只需要知道这块在哪"的算法用：图像滤波要按原位置贴回、形状/模板匹配内部
        /// 自己会搜角度（区域再旋转没有意义，反而让返回角度要多做一次换算）。</para>
        /// <para>圆形时这里是圆的<b>外接框</b>——这类算法本身就要整块，圆形对它没有意义。</para>
        /// </summary>
        public Rectangle BoundsToFrame(FlowRunTransform t, int frameW, int frameH)
        {
            if (IsEmpty) return Rectangle.Empty;

            Rectangle user = (t != null) ? t.ApplyToRect(Rect) : Rect;

            int rx = Math.Max(0, Math.Min(user.X, Math.Max(0, frameW - 1)));
            int ry = Math.Max(0, Math.Min(user.Y, Math.Max(0, frameH - 1)));
            int rw = Math.Max(0, Math.Min(user.Width, frameW - rx));
            int rh = Math.Max(0, Math.Min(user.Height, frameH - ry));
            if (rw <= 0 || rh <= 0) return Rectangle.Empty;
            return new Rectangle(rx, ry, rw, rh);
        }

        /// <summary>
        /// 裁剪出<b>跟随工件姿态</b>的分析图：有旋转走真仿射旋正，否则整数裁剪。
        /// <para>逐位置比对类算法（异常检测、字符识别、OCR-DL）必须用它 —— 取外接框会让图仍是斜的，
        /// 残余 5° 就足以让 256 网格上的特征错位 1.4 个 patch。</para>
        /// </summary>
        /// <param name="usedRect">
        /// 用于"局部坐标 → 整帧坐标"换算的矩形：无旋转时是夹过的外接框，有旋转时是示教矩形。
        /// 后续 <see cref="MapToFrame"/> 必须传它，不能传 <see cref="Rect"/>（未夹边界，会偏）。
        /// </param>
        /// <param name="affine">是否走了真仿射。坐标映射和热图回贴都要按它分支。</param>
        /// <param name="maskOutside">
        /// 圆形区域为 true 时，把圆外像素涂成背景均值，让逐位置算法"看不见"区域外内容。
        /// <para>
        /// 【为什么不默认开】<b>要写回整帧的算法不能开</b>（预处理、图像滤波）：涂过的像素会
        /// 原样贴回，等于破坏图像。只有"只读、按区域内统计"的算法（异常检测、OCR、目标识别）才用它。
        /// </para>
        /// <para>
        /// 【精度说明】这是<b>近似</b>：圆边界处涂色与真实内容交界会形成一条边缘，对边缘敏感的
        /// 异常检测可能把它当成缺陷。要完全精确必须让原生算法接受掩膜（改 C++ 核心循环），
        /// 不在本次范围。
        /// </para>
        /// </param>
        /// <returns>裁剪图；区域非法或越界时为 null。调用方负责释放。</returns>
        public Bitmap Crop(Bitmap frame, FlowRunTransform t, out Rectangle usedRect, out bool affine,
                           bool maskOutside = false)
        {
            usedRect = Rectangle.Empty;
            affine = false;
            if (frame == null || IsEmpty) return null;

            // 圆形：先按外接框裁，再把圆外涂掉（圆对旋转不敏感，不做仿射）
            if (Kind == SearchRegionKind.Circle)
            {
                Rectangle box = BoundsToFrame(t, frame.Width, frame.Height);
                if (box.IsEmpty) return null;

                usedRect = box;
                Bitmap crop = CropPlain(frame, box);
                if (crop == null) return null;

                if (maskOutside)
                {
                    // 圆心/半径按"实际生效"换算：外接框中心就是圆心（位置修正已含在 box 里）
                    var c = new PointF(box.Width / 2f, box.Height / 2f);
                    float r = Math.Min(box.Width, box.Height) / 2f;
                    MaskCircleOutside(crop, c, r);
                }
                return crop;
            }

            affine = NeedsAffine(t);
            if (!affine)
            {
                usedRect = BoundsToFrame(t, frame.Width, frame.Height);
                return usedRect.IsEmpty ? null : CropPlain(frame, usedRect);
            }

            usedRect = Rect;
            return RoiAffineMap.Crop(frame, Rect, AngleDeg, t);
        }

        /// <summary>
        /// 裁剪图局部坐标 → 整帧坐标。
        /// </summary>
        /// <param name="usedRect"><see cref="Crop"/> 的 out 参数。</param>
        /// <param name="affine"><see cref="Crop"/> 的 out 参数。</param>
        public PointF MapToFrame(FlowRunTransform t, Rectangle usedRect, bool affine, double u, double v)
        {
            if (Kind == SearchRegionKind.Circle)
            {
                // 圆走非仿射分支，局部坐标直接加外接框左上角
                return new PointF((float)(usedRect.X + u), (float)(usedRect.Y + v));
            }
            return RoiAffineMap.MapPoint(t, usedRect, AngleDeg, affine, u, v);
        }

        /// <summary>
        /// 整帧上的点是否落在区域内（精确判定，含旋转与圆形）。
        /// <para>做法是<b>逆变换回示教坐标再判</b>，而不是拿外接框判 —— 后者会让旋转 ROI 的
        /// 四个角多算进一大块，颜色提取的点过滤就会把区域外的目标也算进来。</para>
        /// <para>区域为空时返回 true（"不限制"的语义）。</para>
        /// </summary>
        public bool ContainsPoint(FlowRunTransform t, double frameX, double frameY)
        {
            if (IsEmpty) return true;

            PointF p;
            if (t != null && t.IsValid) p = t.ApplyInverseToPoint(frameX, frameY);
            else p = new PointF((float)frameX, (float)frameY);

            if (Kind == SearchRegionKind.Circle)
            {
                float dx = p.X - Center.X;
                float dy = p.Y - Center.Y;
                float r = Radius;
                return dx * dx + dy * dy <= r * r;
            }

            // 旋转矩形：先把点绕中心逆旋转回"正放"坐标，再按轴对齐矩形判。
            // 旧实现漏了这一步 —— 旋转 ROI 的点过滤实际按未旋转矩形算了。
            if (Kind == SearchRegionKind.RotatedRect && Math.Abs(AngleDeg) > 1e-6)
            {
                double rad = -AngleDeg * Math.PI / 180.0;
                double cos = Math.Cos(rad), sin = Math.Sin(rad);
                float cx = Center.X, cy = Center.Y;
                double lx = (p.X - cx) * cos - (p.Y - cy) * sin + cx;
                double ly = (p.X - cx) * sin + (p.Y - cy) * cos + cy;
                return Rect.Contains((int)Math.Round(lx), (int)Math.Round(ly));
            }

            return Rect.Contains((int)Math.Round(p.X), (int)Math.Round(p.Y));
        }

        /// <summary>
        /// 预览用的区域轮廓——画的是<b>实际生效的范围</b>，不是示教值。
        /// <para>
        /// 【为什么必须画生效范围】同一个区域在三种算法里的用法不同：旋正裁剪用的是"跟着工件转的矩形"，
        /// 外接框裁剪用的是"旋转后的轴对齐包围盒"。如果统一按示教矩形画，就会出现
        /// 「框画在一处、算法在另一处干活」——现场第一反应就是"搜索区域没生效"。
        /// </para>
        /// <para>
        /// 【为什么统一成带标签的矩形而不是四条边线】一个流程里往往有好几个节点各带搜索区域，
        /// 全画出来会重叠。带上"哪个节点 + 多大"，现场才能对上号；四条独立边线没地方挂标签。
        /// 顺带把 <c>IsEditable</c> 关掉——这是显示用的，拖一下就会改掉示教值。
        /// </para>
        /// </summary>
        /// <param name="affine">true = 画跟着工件转的矩形；false = 画整帧上的轴对齐外接框。</param>
        /// <param name="label">画在框上的文字（通常是节点名 + 尺寸）。</param>
        public List<IGeometryShape> Outline(FlowRunTransform t, int frameW, int frameH,
                                            bool affine, string label = null)
        {
            var list = new List<IGeometryShape>();

            // 区域为空（宽/高 = 0）在运行时语义是"整幅"，但界面上不能因此什么都不画 ——
            // 否则现场看到的是"这个节点根本没有搜索区域"，与"有区域但限制很松"完全分不清。
            // 这里画一个贴住整帧的框，标签注明「（全图）」，让两种状态都能一眼区分。
            if (IsEmpty)
            {
                if (frameW <= 0 || frameH <= 0) return list;
                var full = new RotatedRectShape(
                    new PointF(frameW / 2f, frameH / 2f), frameW, frameH, 0f);
                full.StrokeColor = FlowShapes.ColorRoi;
                full.LineWidth = FlowShapes.ThinLine;
                full.IsEditable = false;
                full.Name = FlowShapes.AuxContourName;
                full.Label = (string.IsNullOrEmpty(label) ? "搜索区域" : label) + "（全图）";
                list.Add(full);
                return list;
            }

            // 圆形：画真正的圆（不是外接框），否则"画了圆却按方框显示"同样会误导
            if (Kind == SearchRegionKind.Circle)
            {
                PointF cc = (t != null) ? RoiAffineMap.FrameCenter(t, Rect) : Center;
                var circle = new CircleShape(cc, Radius);
                circle.StrokeColor = FlowShapes.ColorRoi;
                circle.LineWidth = FlowShapes.ThinLine;
                circle.IsEditable = false;
                circle.Name = FlowShapes.AuxContourName;
                if (!string.IsNullOrEmpty(label)) circle.Label = label;
                list.Add(circle);
                return list;
            }

            PointF center;
            float w, h, angle;
            if (!affine || t == null)
            {
                Rectangle bounds = BoundsToFrame(t, frameW, frameH);
                if (bounds.IsEmpty) return list;
                center = new PointF(bounds.X + bounds.Width / 2f, bounds.Y + bounds.Height / 2f);
                w = bounds.Width;
                h = bounds.Height;
                angle = 0f;
            }
            else
            {
                center = RoiAffineMap.FrameCenter(t, Rect);
                w = Rect.Width;
                h = Rect.Height;
                angle = (float)EffectiveAngle(t);
            }

            var rr = new RotatedRectShape(center, w, h, angle);
            rr.StrokeColor = FlowShapes.ColorRoi;
            rr.LineWidth = FlowShapes.ThinLine;
            rr.IsEditable = false;
            rr.Name = FlowShapes.AuxContourName;
            if (!string.IsNullOrEmpty(label)) rr.Label = label;
            list.Add(rr);
            return list;
        }

        /// <summary>整数裁剪（保留原像素格式，逐像素一致）。</summary>
        private static Bitmap CropPlain(Bitmap src, Rectangle roi)
        {
            Rectangle real = Rectangle.Intersect(roi, new Rectangle(0, 0, src.Width, src.Height));
            if (real.Width <= 0 || real.Height <= 0) return null;
            return src.Clone(real, src.PixelFormat);
        }

        /// <summary>
        /// 把圆外的像素涂成"圆外采样均值"，让逐位置比对类算法看不到区域外内容。
        /// <para>
        /// 【为什么不用纯黑】纯黑与真实内容在圆周上形成一条强边缘，对边缘敏感的异常检测
        /// 会把它当成缺陷。用周边均值能把这条边降到最低（不消除，但不会误判成明显缺陷）。
        /// </para>
        /// <para>
        /// 【只对"只读"算法用】涂过的图如果被贴回整帧（预处理 / 图像滤波），等于破坏图像。
        /// </para>
        /// </summary>
        private static void MaskCircleOutside(Bitmap bmp, PointF center, float radius)
        {
            if (bmp == null || radius <= 0) return;

            Color bg = EstimateOutsideColor(bmp, center, radius);

            using (var g = Graphics.FromImage(bmp))
            using (var path = new GraphicsPath())
            {
                // 外框 + 圆，Alternate 填充模式 → 只填「矩形减去圆」的部分
                path.FillMode = FillMode.Alternate;
                path.AddRectangle(new Rectangle(0, 0, bmp.Width, bmp.Height));
                path.AddEllipse(center.X - radius, center.Y - radius, radius * 2f, radius * 2f);

                using (var brush = new SolidBrush(bg))
                    g.FillPath(brush, path);
            }
        }

        /// <summary>采样圆外若干点估一个背景色（避免逐像素统计，5MP 也能瞬间完成）。</summary>
        private static Color EstimateOutsideColor(Bitmap bmp, PointF center, float radius)
        {
            int rs = 0, gs = 0, bs = 0, n = 0;
            float rr = radius * 1.08f;      // 稍微出圈一点，避开圆周上的真实边缘

            for (int i = 0; i < 32; i++)
            {
                double a = i * Math.PI * 2.0 / 32.0;
                int px = (int)Math.Round(center.X + rr * Math.Cos(a));
                int py = (int)Math.Round(center.Y + rr * Math.Sin(a));
                if (px < 0 || py < 0 || px >= bmp.Width || py >= bmp.Height) continue;

                Color c = bmp.GetPixel(px, py);
                rs += c.R; gs += c.G; bs += c.B; n++;
            }

            if (n == 0) return Color.Black;
            return Color.FromArgb(rs / n, gs / n, bs / n);
        }
    }
}
