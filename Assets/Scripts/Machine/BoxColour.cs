using UnityEngine;

// The real colour of a box. Only the colour sensor reads it; what a colour means is PLC logic.
public class BoxColour : MonoBehaviour
{
    // Same codes as E_Colour in the PLC: 1 = red, 2 = green.
    public const int Red = 1;
    public const int Green = 2;

    public int Code;
}
