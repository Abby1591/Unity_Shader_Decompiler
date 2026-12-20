using System.Text;

namespace AssetStudio;

public class ShaderSubProgram
    {
        public int m_Version;
        public ShaderGpuProgramType m_ProgramType;
        public string[] m_Keywords;
        public string[] m_LocalKeywords;
        public byte[] m_ProgramCode;
        
        public ShaderSubProgram(BinaryReader reader) : this(reader, reader.BaseStream.Length) { }

        // The serialized entry has its own end, independent of the blob's end.
        // Validate every length before allocating; ReadBytes can otherwise
        // allocate based on a parameter record misread as a program header.
        internal ShaderSubProgram(BinaryReader reader, long entryEnd)
        {
            if (entryEnd < reader.BaseStream.Position || entryEnd > reader.BaseStream.Length)
                throw new InvalidDataException("Invalid shader subprogram boundary.");

            m_Version = ReadInt32(reader, entryEnd);
            m_ProgramType = (ShaderGpuProgramType)ReadInt32(reader, entryEnd);
            Skip(reader, entryEnd, 12 + (m_Version >= 201608170 ? 4 : 0));
            m_Keywords = ReadKeywords(reader, entryEnd);
            m_LocalKeywords = m_Version >= 201806140 && m_Version < 202012090
                ? ReadKeywords(reader, entryEnd) : Array.Empty<string>();
            m_ProgramCode = ReadArray(reader, entryEnd);
            Align(reader, entryEnd);
        }

        private static void Require(BinaryReader reader, long end, long count)
        {
            if (count < 0 || count > end - reader.BaseStream.Position)
                throw new InvalidDataException("Shader subprogram field exceeds entry boundary.");
        }

        private static int ReadInt32(BinaryReader reader, long end)
        {
            Require(reader, end, sizeof(int));
            return reader.ReadInt32();
        }

        private static void Skip(BinaryReader reader, long end, long count)
        {
            Require(reader, end, count);
            reader.BaseStream.Position += count;
        }

        private static void Align(BinaryReader reader, long end)
        {
            // Preserve the original absolute stream alignment, even when
            // the enclosing entry begins at a non-aligned offset.
            Skip(reader, end, (4 - (reader.BaseStream.Position & 3)) & 3);
        }

        private static byte[] ReadArray(BinaryReader reader, long end)
        {
            int count = ReadInt32(reader, end);
            Require(reader, end, count);
            if (count == 0) return Array.Empty<byte>();
            byte[] data = reader.ReadBytes(count);
            if (data.Length != count) throw new EndOfStreamException();
            return data;
        }

        private static string[] ReadKeywords(BinaryReader reader, long end)
        {
            int count = ReadInt32(reader, end);
            // Every keyword needs at least a four-byte length prefix.
            Require(reader, end, (long)count * sizeof(int));
            if (count == 0) return Array.Empty<string>();
            var result = new string[count];
            for (int i = 0; i < count; i++)
            {
                byte[] bytes = ReadArray(reader, end);
                Align(reader, end);
                result[i] = Encoding.UTF8.GetString(bytes);
            }
            return result;
        }

        public string Export()
        {
            var sb = new StringBuilder();
            if (m_Keywords.Length > 0)
            {
                sb.Append("Keywords { ");
                foreach (string keyword in m_Keywords)
                {
                    sb.Append($"\"{keyword}\" ");
                }
                sb.Append("}\n");
            }
            if (m_LocalKeywords != null && m_LocalKeywords.Length > 0)
            {
                sb.Append("Local Keywords { ");
                foreach (string keyword in m_LocalKeywords)
                {
                    sb.Append($"\"{keyword}\" ");
                }
                sb.Append("}\n");
            }

            sb.Append("\"");
            if (m_ProgramCode.Length > 0)
            {
                switch (m_ProgramType)
                {
                    case ShaderGpuProgramType.GLLegacy:
                    case ShaderGpuProgramType.GLES31AEP:
                    case ShaderGpuProgramType.GLES31:
                    case ShaderGpuProgramType.GLES3:
                    case ShaderGpuProgramType.GLES:
                    case ShaderGpuProgramType.GLCore32:
                    case ShaderGpuProgramType.GLCore41:
                    case ShaderGpuProgramType.GLCore43:
                        sb.Append(Encoding.UTF8.GetString(m_ProgramCode));
                        break;
                    case ShaderGpuProgramType.DX9VertexSM20:
                    case ShaderGpuProgramType.DX9VertexSM30:
                    case ShaderGpuProgramType.DX9PixelSM20:
                    case ShaderGpuProgramType.DX9PixelSM30:
                        {
                            /*var shaderBytecode = new ShaderBytecode(m_ProgramCode);
                            sb.Append(shaderBytecode.Disassemble());*/
                            sb.Append("// shader disassembly not supported on DXBC");
                            break;
                        }
                    case ShaderGpuProgramType.DX10Level9Vertex:
                    case ShaderGpuProgramType.DX10Level9Pixel:
                    case ShaderGpuProgramType.DX11VertexSM40:
                    case ShaderGpuProgramType.DX11VertexSM50:
                    case ShaderGpuProgramType.DX11PixelSM40:
                    case ShaderGpuProgramType.DX11PixelSM50:
                    case ShaderGpuProgramType.DX11GeometrySM40:
                    case ShaderGpuProgramType.DX11GeometrySM50:
                    case ShaderGpuProgramType.DX11HullSM50:
                    case ShaderGpuProgramType.DX11DomainSM50:
                        {
                            /*int start = 6;
                            if (m_Version == 201509030) // 5.3
                            {
                                start = 5;
                            }
                            var buff = new byte[m_ProgramCode.Length - start];
                            Buffer.BlockCopy(m_ProgramCode, start, buff, 0, buff.Length);
                            var shaderBytecode = new ShaderBytecode(buff);
                            sb.Append(shaderBytecode.Disassemble());*/
                            sb.Append("// shader disassembly not supported on DXBC");
                            break;
                        }
                    case ShaderGpuProgramType.MetalVS:
                    case ShaderGpuProgramType.MetalFS:
                        using (var reader = new BinaryReader(new MemoryStream(m_ProgramCode)))
                        {
                            var fourCC = reader.ReadUInt32();
                            if (fourCC == 0xf00dcafe)
                            {
                                int offset = reader.ReadInt32();
                                reader.BaseStream.Position = offset;
                            }
                            var entryName = reader.ReadStringToNull();
                            var buff = reader.ReadBytes((int)(reader.BaseStream.Length - reader.BaseStream.Position));
                            sb.Append(Encoding.UTF8.GetString(buff));
                        }
                        break;
                    case ShaderGpuProgramType.SPIRV:
                        // SPIR-V disassembly was removed with the vendored Unity\Spirv
                        // grammar; the decompiler only processes DX11 subprograms.
                        sb.Append("// shader disassembly not supported on SPIRV");
                        break;
                    case ShaderGpuProgramType.ConsoleVS:
                    case ShaderGpuProgramType.ConsoleFS:
                    case ShaderGpuProgramType.ConsoleHS:
                    case ShaderGpuProgramType.ConsoleDS:
                    case ShaderGpuProgramType.ConsoleGS:
                        sb.Append(Encoding.UTF8.GetString(m_ProgramCode));
                        break;
                    default:
                        sb.Append($"//shader disassembly not supported on {m_ProgramType}");
                        break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }
    }