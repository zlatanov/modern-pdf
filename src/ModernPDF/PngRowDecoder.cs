namespace ModernPDF;

internal static class PngRowDecoder
{
    internal static bool TryDecode(
        byte[] inflatedBytes, int rowLength, int bytesPerPixel, out byte[]? decodedPixels, out string? error)
    {
        decodedPixels = null;
        error = null;
        if (rowLength <= 0 || rowLength == int.MaxValue || inflatedBytes.Length % (rowLength + 1) != 0)
        {
            error = "PNG predictor data contains an incomplete row.";
            return false;
        }

        int height = inflatedBytes.Length / (rowLength + 1);
        if (height == 0)
        {
            decodedPixels = [];
            return true;
        }

        byte[] reconstructed = new byte[height * rowLength];
        byte[] previousRow = new byte[rowLength];
        byte[] currentRow = new byte[rowLength];
        int sourceOffset = 0;
        int destinationOffset = 0;
        for (int row = 0; row < height; row++)
        {
            byte filterType = inflatedBytes[sourceOffset++];
            for (int column = 0; column < rowLength; column++)
            {
                int raw = inflatedBytes[sourceOffset++];
                int left = column >= bytesPerPixel ? currentRow[column - bytesPerPixel] : 0;
                int up = previousRow[column];
                int upperLeft = column >= bytesPerPixel ? previousRow[column - bytesPerPixel] : 0;
                int value = filterType switch
                {
                    0 => raw,
                    1 => raw + left,
                    2 => raw + up,
                    3 => raw + ((left + up) / 2),
                    4 => raw + PaethPredictor(left, up, upperLeft),
                    _ => -1,
                };
                if (value < 0)
                {
                    error = $"PNG uses unsupported filter type '{filterType}'.";
                    return false;
                }

                currentRow[column] = (byte)value;
            }

            Buffer.BlockCopy(currentRow, 0, reconstructed, destinationOffset, rowLength);
            destinationOffset += rowLength;
            (previousRow, currentRow) = (currentRow, previousRow);
        }

        decodedPixels = reconstructed;
        return true;
    }

    private static int PaethPredictor(int left, int up, int upperLeft)
    {
        int prediction = left + up - upperLeft;
        int leftDelta = Math.Abs(prediction - left);
        int upDelta = Math.Abs(prediction - up);
        int upperLeftDelta = Math.Abs(prediction - upperLeft);
        if (leftDelta <= upDelta && leftDelta <= upperLeftDelta)
        {
            return left;
        }

        if (upDelta <= upperLeftDelta)
        {
            return up;
        }

        return upperLeft;
    }
}
