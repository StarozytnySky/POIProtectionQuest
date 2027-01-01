namespace POIProtectionQuest.Core
{
    /// <summary>Represents the inclusive world-space bounds of a POI prefab.</summary>
    public sealed class PoiBounds
    {
        /// <summary>Initializes a POI bounds value.</summary>
        public PoiBounds(int minX, int minY, int minZ, int maxX, int maxY, int maxZ)
        {
            MinX = minX;
            MinY = minY;
            MinZ = minZ;
            MaxX = maxX;
            MaxY = maxY;
            MaxZ = maxZ;
        }

        /// <summary>Gets the minimum X coordinate.</summary>
        public int MinX { get; }
        /// <summary>Gets the minimum Y coordinate.</summary>
        public int MinY { get; }
        /// <summary>Gets the minimum Z coordinate.</summary>
        public int MinZ { get; }
        /// <summary>Gets the maximum X coordinate.</summary>
        public int MaxX { get; }
        /// <summary>Gets the maximum Y coordinate.</summary>
        public int MaxY { get; }
        /// <summary>Gets the maximum Z coordinate.</summary>
        public int MaxZ { get; }

        /// <summary>Checks whether a block coordinate belongs to these bounds.</summary>
        public bool Contains(int x, int y, int z)
        {
            return x >= MinX && x <= MaxX
                && y >= MinY && y <= MaxY
                && z >= MinZ && z <= MaxZ;
        }

        /// <summary>Creates a stable key fragment for this bounds value.</summary>
        public string ToKey()
        {
            return MinX + "," + MinY + "," + MinZ + ":" + MaxX + "," + MaxY + "," + MaxZ;
        }
    }
}
