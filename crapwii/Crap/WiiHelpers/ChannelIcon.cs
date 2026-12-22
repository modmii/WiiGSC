using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Wii
{
    /// <summary>
    /// Checks whether the animated icon of an opening.bnr fits into the Wii Menu.
    ///
    /// The Wii Menu builds the layout of every channel icon (panes, materials, animations) in a heap of
    /// 0x8000 bytes and does not check for failed allocations. An icon with too many panes makes it write
    /// to a null pointer on every boot: a banner brick. The disc itself is fine, only a channel is affected.
    /// The numbers below are the sizes of the objects the Wii Menu (4.3U) allocates.
    /// </summary>
    public class ChannelIcon
    {
        /// <summary>What is left of the 0x8000 bytes after the heap's own headers</summary>
        public const int HeapSize = 32620;
        /// <summary>Icons have to stay this far below the limit</summary>
        public const int SafetyMargin = 512;

        private const int BlockHeader = 16;
        private const int ImetSize = 0x600;

        private class Section
        {
            public string Magic;
            public byte[] Data;
        }

        private class Picture
        {
            public int Index;
            public bool Repeated;
            public double Area;
        }

        /// <summary>
        /// Returns the heap size in bytes the Wii Menu needs for the icon of this opening.bnr / 00000000.app
        /// </summary>
        public static int GetRequiredHeap(byte[] banner)
        {
            byte[] icon = GetIconArchive(banner);
            int layout, animation;
            Measure(icon, out layout, out animation);
            return layout + animation;
        }

        public static bool FitsWiiMenu(byte[] banner)
        {
            return GetRequiredHeap(banner) <= HeapSize - SafetyMargin;
        }

        /// <summary>
        /// Returns a banner whose icon fits into the Wii Menu, or the same array if it already does.
        /// Pictures are removed from the icon until it fits: first the smallest of those that share their
        /// texture with others (particles such as stars), then the smallest of the rest.
        /// Throws an exception if that is not enough.
        /// </summary>
        public static byte[] MakeSafe(byte[] banner)
        {
            byte[] icon = GetIconArchive(banner);
            int layoutSize, animationSize;
            int layoutNode = Measure(icon, out layoutSize, out animationSize);
            if (layoutSize + animationSize <= HeapSize - SafetyMargin) return banner;

            int offset = ReadInt(icon, layoutNode + 4);
            int length = ReadInt(icon, layoutNode + 8);
            byte[] layout = Slice(icon, offset, length);
            List<Section> sections = ReadSections(layout);

            foreach (Picture picture in GetRemovablePictures(sections))
            {
                sections[picture.Index] = null;
                if (MeasureLayout(sections) + animationSize <= HeapSize - SafetyMargin)
                {
                    byte[] smaller = WriteSections(layout, sections);
                    Array.Clear(icon, offset, length);
                    Array.Copy(smaller, 0, icon, offset, smaller.Length);
                    WriteInt(icon, layoutNode + 8, smaller.Length);
                    return ReplaceIcon(banner, icon);
                }
            }
            throw new Exception("The icon of this banner is too complex for the Wii Menu");
        }

        #region Heap usage
        private static int Block(int size)
        {
            return size == 0 ? 0 : ((size + 3) & ~3) + BlockHeader;
        }

        /// <summary>Returns the U8 node of the layout</summary>
        private static int Measure(byte[] icon, out int layoutSize, out int animationSize)
        {
            int layoutNode = -1;
            layoutSize = 0;
            animationSize = 0;
            foreach (KeyValuePair<string, int> file in GetFiles(icon))
            {
                byte[] data = Slice(icon, ReadInt(icon, file.Value + 4), ReadInt(icon, file.Value + 8));
                if (file.Key.EndsWith(".brlyt"))
                {
                    layoutNode = file.Value;
                    layoutSize = MeasureLayout(ReadSections(data));
                }
                else if (file.Key.EndsWith(".brlan"))
                {
                    //Only one of the animations is loaded
                    animationSize = Math.Max(animationSize, MeasureAnimation(ReadSections(data)));
                }
            }
            if (layoutNode == -1) throw new Exception("The icon has no layout");
            return layoutNode;
        }

        private static int MeasureLayout(List<Section> sections)
        {
            int size = Block(1408) + Block(12);
            byte[] materials = null;

            foreach (Section section in sections)
            {
                if (section == null) continue;
                byte[] data = section.Data;
                switch (section.Magic)
                {
                    case "mat1":
                        materials = data;
                        break;
                    case "pan1":
                    case "bnd1":
                        size += Block(212);
                        break;
                    case "pic1":
                        size += Block(236) + Block(data.Length - 0x60) + MeasureMaterial(materials, ReadShort(data, 0x5c));
                        break;
                    case "txt1":
                        //The text buffer, and the font if it is not one of the Wii Menu's own
                        size += Block(256) + Block(ReadShort(data, 0x4c)) + Block(24) + MeasureMaterial(materials, ReadShort(data, 0x50));
                        break;
                    case "wnd1":
                        int content = ReadInt(data, 0x60);
                        int frames = data[0x5c];
                        size += Block(260) + Block(32 * data[content + 18]) + Block(8 * frames);
                        size += MeasureMaterial(materials, ReadShort(data, content + 16));
                        for (int i = 0; i < frames; i++)
                        {
                            int frame = ReadInt(data, ReadInt(data, 0x64) + 4 * i);
                            size += MeasureMaterial(materials, ReadShort(data, frame));
                        }
                        break;
                    case "grp1":
                        if (ReadString(data, 8, 16) != "RootGroup")
                            size += Block(44) + Block(12) * ReadShort(data, 24);
                        break;
                }
            }
            return size;
        }

        private static int MeasureMaterial(byte[] materials, int index)
        {
            uint flags = (uint)ReadInt(materials, ReadInt(materials, 12 + 4 * index) + 0x3c);
            int size = 0;
            size += 32 * (int)(flags & 15);         //Textures
            size += 20 * (int)(flags >> 4 & 15);    //Texture matrices
            size += 4 * (int)(flags >> 8 & 15);     //Texture coordinates
            size += 4 * (int)(flags >> 12 & 1);     //Swap table
            size += 20 * (int)(flags >> 13 & 3);    //Indirect matrices
            size += 4 * (int)(flags >> 15 & 7);     //Indirect stages
            size += 16 * (int)(flags >> 18 & 31);   //TEV stages
            size += 4 * (int)(flags >> 23 & 1);     //Alpha compare
            size += 4 * (int)(flags >> 24 & 1);     //Blend mode
            size += 4 * (int)(flags >> 25 & 1);     //Channel control
            size += 4 * (int)(flags >> 27 & 1);     //Material color
            return Block(92) + Block(size);
        }

        private static int MeasureAnimation(List<Section> sections)
        {
            int size = 0;
            foreach (Section section in sections)
            {
                if (section.Magic == "pai1")
                    size += Block(32) + Block(52) + Block(4 * ReadShort(section.Data, 12)) + Block(16 * ReadShort(section.Data, 14));
            }
            return size;
        }
        #endregion

        #region Repair
        private static List<Picture> GetRemovablePictures(List<Section> sections)
        {
            List<Picture> pictures = new List<Picture>();
            Dictionary<int, int> textureUse = new Dictionary<int, int>();
            Dictionary<Picture, int> textures = new Dictionary<Picture, int>();
            Stack<double> parents = new Stack<double>();
            double parentScale = 1, scale = 1;
            byte[] materials = null;

            for (int i = 0; i < sections.Count; i++)
            {
                byte[] data = sections[i].Data;
                switch (sections[i].Magic)
                {
                    case "mat1":
                        materials = data;
                        break;
                    case "pas1":
                        parents.Push(parentScale);
                        parentScale = scale;
                        break;
                    case "pae1":
                        parentScale = parents.Pop();
                        break;
                    case "pan1":
                    case "bnd1":
                    case "wnd1":
                    case "txt1":
                    case "pic1":
                        scale = parentScale * ReadFloat(data, 0x3c) * ReadFloat(data, 0x40);
                        if (sections[i].Magic != "pic1") break;

                        int material = ReadInt(materials, 12 + 4 * ReadShort(data, 0x5c));
                        int texture = (ReadInt(materials, material + 0x3c) & 15) == 0 ? -1 : ReadShort(materials, material + 0x40);
                        int use;
                        textureUse.TryGetValue(texture, out use);
                        textureUse[texture] = use + 1;

                        //A picture with children has to stay
                        if (i + 1 < sections.Count && sections[i + 1].Magic == "pas1") break;
                        Picture picture = new Picture();
                        picture.Index = i;
                        picture.Area = Math.Abs(scale * ReadFloat(data, 0x44) * ReadFloat(data, 0x48));
                        pictures.Add(picture);
                        textures[picture] = texture;
                        break;
                }
            }
            foreach (Picture picture in pictures)
                picture.Repeated = textures[picture] != -1 && textureUse[textures[picture]] > 1;

            pictures.Sort(delegate(Picture a, Picture b)
            {
                if (a.Repeated != b.Repeated) return a.Repeated ? -1 : 1;
                int order = a.Area.CompareTo(b.Area);
                return order != 0 ? order : a.Index.CompareTo(b.Index);
            });
            return pictures;
        }

        private static byte[] WriteSections(byte[] original, List<Section> sections)
        {
            MemoryStream stream = new MemoryStream();
            int count = 0;
            stream.Write(original, 0, ReadShort(original, 12));
            foreach (Section section in sections)
            {
                if (section == null) continue;
                stream.Write(section.Data, 0, section.Data.Length);
                count++;
            }
            byte[] result = stream.ToArray();
            WriteInt(result, 8, result.Length);
            result[14] = (byte)(count >> 8);
            result[15] = (byte)count;
            return result;
        }

        /// <summary>
        /// The unpacked size of the icon stays the same, so the IMET header with its checksum stays valid
        /// </summary>
        private static byte[] ReplaceIcon(byte[] banner, byte[] icon)
        {
            int start = GetArchiveStart(banner);
            byte[] archive = Slice(banner, start, banner.Length - start);
            MemoryStream stream = new MemoryStream();
            stream.Write(archive, 0, ReadInt(archive, 12));

            foreach (KeyValuePair<string, int> file in GetFiles(archive))
            {
                byte[] data = Slice(archive, ReadInt(archive, file.Value + 4), ReadInt(archive, file.Value + 8));
                if (file.Key == "icon.bin") data = U8.AddHeaderIMD5(icon);
                while (stream.Length % 32 != 0) stream.WriteByte(0);
                WriteInt(archive, file.Value + 4, (int)stream.Length);
                WriteInt(archive, file.Value + 8, data.Length);
                stream.Write(data, 0, data.Length);
            }
            while (stream.Length % 64 != 0) stream.WriteByte(0);

            byte[] result = new byte[start + stream.Length];
            Array.Copy(banner, result, start);
            stream.ToArray().CopyTo(result, start);
            Array.Copy(archive, 0, result, start, ReadInt(archive, 12));    //The nodes have changed
            return result;
        }
        #endregion

        #region File formats
        private static int GetArchiveStart(byte[] banner)
        {
            //Discs have the header at 0x40, installed channels at 0x80
            foreach (int position in new int[] { 0x40, 0x80 })
            {
                if (ReadString(banner, position, 4) == "IMET") return position - 0x40 + ImetSize;
            }
            throw new Exception("The banner has no IMET header");
        }

        private static byte[] GetIconArchive(byte[] banner)
        {
            int start = GetArchiveStart(banner);
            byte[] archive = Slice(banner, start, banner.Length - start);
            foreach (KeyValuePair<string, int> file in GetFiles(archive))
            {
                if (file.Key != "icon.bin") continue;
                byte[] icon = Slice(archive, ReadInt(archive, file.Value + 4), ReadInt(archive, file.Value + 8));
                if (ReadString(icon, 0, 4) == "IMD5") icon = Slice(icon, 32, icon.Length - 32);
                if (ReadString(icon, 0, 4) == "LZ77") icon = Lz77.Decompress(icon, 0);
                return icon;
            }
            throw new Exception("The banner has no icon");
        }

        /// <summary>Returns the name and the node offset of every file in a U8 archive</summary>
        private static List<KeyValuePair<string, int>> GetFiles(byte[] archive)
        {
            if (ReadInt(archive, 0) != 0x55AA382D) throw new Exception("Not a U8 archive");
            List<KeyValuePair<string, int>> files = new List<KeyValuePair<string, int>>();
            int root = ReadInt(archive, 4);
            int count = ReadInt(archive, root + 8);
            for (int i = 1; i < count; i++)
            {
                int node = root + 12 * i;
                if (archive[node] != 0) continue;
                int name = root + 12 * count + (ReadInt(archive, node) & 0xFFFFFF);
                files.Add(new KeyValuePair<string, int>(ReadString(archive, name, archive.Length - name), node));
            }
            return files;
        }

        private static List<Section> ReadSections(byte[] file)
        {
            List<Section> sections = new List<Section>();
            int position = ReadShort(file, 12);
            int count = ReadShort(file, 14);
            for (int i = 0; i < count; i++)
            {
                Section section = new Section();
                section.Magic = ReadString(file, position, 4);
                section.Data = Slice(file, position, ReadInt(file, position + 4));
                sections.Add(section);
                position += section.Data.Length;
            }
            return sections;
        }

        private static byte[] Slice(byte[] data, int offset, int length)
        {
            byte[] result = new byte[length];
            Array.Copy(data, offset, result, 0, length);
            return result;
        }

        private static int ReadShort(byte[] data, int offset)
        {
            return data[offset] << 8 | data[offset + 1];
        }

        private static int ReadInt(byte[] data, int offset)
        {
            return data[offset] << 24 | data[offset + 1] << 16 | data[offset + 2] << 8 | data[offset + 3];
        }

        private static float ReadFloat(byte[] data, int offset)
        {
            return BitConverter.ToSingle(BitConverter.GetBytes(ReadInt(data, offset)), 0);
        }

        private static string ReadString(byte[] data, int offset, int maxLength)
        {
            int length = 0;
            while (length < maxLength && offset + length < data.Length && data[offset + length] != 0) length++;
            return Encoding.ASCII.GetString(data, offset, length);
        }

        private static void WriteInt(byte[] data, int offset, int value)
        {
            data[offset] = (byte)(value >> 24);
            data[offset + 1] = (byte)(value >> 16);
            data[offset + 2] = (byte)(value >> 8);
            data[offset + 3] = (byte)value;
        }
        #endregion
    }
}
