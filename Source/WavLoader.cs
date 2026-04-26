using System;
using UnityEngine;

namespace RedEye
{
    // Minimal WAV decoder - parses RIFF/WAVE headers and converts PCM samples
    // into floats for AudioClip.SetData. Supports 8/16/24/32-bit PCM, mono or stereo.
    // No external libraries, no file I/O - everything from a byte array.
    public static class WavLoader
    {
        public static AudioClip LoadFromBytes(byte[] data, string clipName)
        {
            if (data == null || data.Length < 44) return null;

            // RIFF header check
            if (data[0] != 'R' || data[1] != 'I' || data[2] != 'F' || data[3] != 'F') return null;
            if (data[8] != 'W' || data[9] != 'A' || data[10] != 'V' || data[11] != 'E') return null;

            int fmtOffset  = FindChunk(data, "fmt ");
            int dataOffset = FindChunk(data, "data");
            if (fmtOffset < 0 || dataOffset < 0) return null;

            short format        = BitConverter.ToInt16(data, fmtOffset + 8);
            short channels      = BitConverter.ToInt16(data, fmtOffset + 10);
            int   sampleRate    = BitConverter.ToInt32(data, fmtOffset + 12);
            short bitsPerSample = BitConverter.ToInt16(data, fmtOffset + 22);

            if (format != 1) return null; // 1 = PCM

            int dataSize       = BitConverter.ToInt32(data, dataOffset + 4);
            int sampleStart    = dataOffset + 8;
            int bytesPerSample = bitsPerSample / 8;
            if (bytesPerSample == 0) return null;

            int totalSamples = dataSize / bytesPerSample;
            int frameCount   = totalSamples / channels;
            float[] samples  = new float[totalSamples];

            // Convert PCM int samples to floats in [-1, 1]
            switch (bitsPerSample)
            {
                case 8:
                    // 8-bit PCM is unsigned, centered at 128
                    for (int i = 0; i < totalSamples; i++)
                        samples[i] = (data[sampleStart + i] - 128) / 128f;
                    break;

                case 16:
                    for (int i = 0; i < totalSamples; i++)
                    {
                        short s = BitConverter.ToInt16(data, sampleStart + i * 2);
                        samples[i] = s / 32768f;
                    }
                    break;

                case 24:
                    for (int i = 0; i < totalSamples; i++)
                    {
                        int b0 = data[sampleStart + i * 3];
                        int b1 = data[sampleStart + i * 3 + 1];
                        int b2 = data[sampleStart + i * 3 + 2];
                        int v = (b2 << 16) | (b1 << 8) | b0;
                        if ((v & 0x800000) != 0) v |= unchecked((int)0xFF000000); // sign-extend
                        samples[i] = v / 8388608f;
                    }
                    break;

                case 32:
                    for (int i = 0; i < totalSamples; i++)
                    {
                        int v = BitConverter.ToInt32(data, sampleStart + i * 4);
                        samples[i] = v / 2147483648f;
                    }
                    break;

                default:
                    return null;
            }

            var clip = AudioClip.Create(clipName, frameCount, channels, sampleRate, false);
            clip.SetData(samples, 0);
            return clip;
        }

        // Walks the RIFF chunk list looking for a chunk with the given 4-byte ID.
        // Chunks are: [4 bytes ID][4 bytes size][size bytes data][optional pad byte if size is odd]
        private static int FindChunk(byte[] data, string id)
        {
            int offset = 12; // skip "RIFF<size>WAVE"
            while (offset < data.Length - 8)
            {
                if (data[offset]     == id[0] && data[offset + 1] == id[1] &&
                    data[offset + 2] == id[2] && data[offset + 3] == id[3])
                    return offset;

                int chunkSize = BitConverter.ToInt32(data, offset + 4);
                offset += 8 + chunkSize;
                if ((chunkSize & 1) != 0) offset++; // pad byte for odd-sized chunks
            }
            return -1;
        }
    }
}
