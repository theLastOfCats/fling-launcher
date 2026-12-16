using AwAUI.Svg;

namespace FlingLauncher.AwAUI;

/// <summary>Pre-parsed immutable SVG documents shared across the AwAUI workbench.</summary>
internal static class Icons
{
    public static readonly SvgDocument Logo = SvgDocument.Parse("""
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 256 256" width="256" height="256">
          <defs>
            <linearGradient id="bg" x1="24" y1="16" x2="232" y2="240" gradientUnits="userSpaceOnUse">
              <stop offset="0%" stop-color="#223B54"/>
              <stop offset="100%" stop-color="#12202E"/>
            </linearGradient>
            <linearGradient id="accent" x1="126" y1="66" x2="208" y2="190" gradientUnits="userSpaceOnUse">
              <stop offset="0%" stop-color="#8FD4FF"/>
              <stop offset="100%" stop-color="#4A9EFF"/>
            </linearGradient>
            <linearGradient id="rim" x1="24" y1="12" x2="232" y2="244" gradientUnits="userSpaceOnUse">
              <stop offset="0%" stop-color="#4B7499"/>
              <stop offset="100%" stop-color="#274059"/>
            </linearGradient>
          </defs>
          <rect x="12" y="12" width="232" height="232" rx="54" fill="url(#bg)" stroke="url(#rim)" stroke-width="5"/>
          <path d="M 50,66 L 138,66 L 126,90 L 76,90 L 76,118 L 120,118 L 110,142 L 76,142 L 76,190 L 50,190 Z" fill="#F0F6FC"/>
          <path d="M 132,96 L 158,96 L 158,166 L 208,166 L 194,190 L 132,190 Z" fill="url(#accent)"/>
          <path d="M 168,66 L 210,66 L 210,108 L 195,108 L 195,91 L 176,110 L 166,100 L 185,81 L 168,81 Z" fill="url(#accent)"/>
        </svg>
        """);

    public static readonly SvgDocument Moon = SvgDocument.Parse("""
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 16 16" width="16" height="16">
          <path d="M 13.2,10.1 A 5.6,5.6 0 1 1 5.9,2.8 A 4.4,4.4 0 0 0 13.2,10.1 Z" fill="currentColor"/>
        </svg>
        """);

    public static readonly SvgDocument Sun = SvgDocument.Parse("""
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 16 16" width="16" height="16">
          <circle cx="8" cy="8" r="2.8" fill="none" stroke="currentColor" stroke-width="1.6"/>
          <path d="M 8,1 L 8,3 M 8,13 L 8,15 M 1,8 L 3,8 M 13,8 L 15,8 M 3,11 L 4.5,9.5 M 11.5,6.5 L 13,5 M 13,11 L 11.5,9.5 M 4.5,6.5 L 3,5"
                fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round"/>
        </svg>
        """);

    public static readonly SvgDocument EyeOff = SvgDocument.Parse("""
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 14 14" width="14" height="14">
          <path d="M 1.5,7 C 3,4.2 5,3 7,3 C 9,3 11,4.2 12.5,7 C 11,9.8 9,11 7,11 C 5,11 3,9.8 1.5,7 Z M 2,2 L 12,12"
                fill="none" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" stroke-linejoin="round"/>
        </svg>
        """);

    public static readonly SvgDocument Eye = SvgDocument.Parse("""
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 14 14" width="14" height="14">
          <path d="M 1.5,7 C 3,4.2 5,3 7,3 C 9,3 11,4.2 12.5,7 C 11,9.8 9,11 7,11 C 5,11 3,9.8 1.5,7 Z"
                fill="none" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" stroke-linejoin="round"/>
          <circle cx="7" cy="7" r="2" fill="none" stroke="currentColor" stroke-width="1.4"/>
        </svg>
        """);

    public static readonly SvgDocument ExternalLink = SvgDocument.Parse("""
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 12 12" width="12" height="12">
          <path d="M 6.5,2 L 10.5,2 L 10.5,6 M 5,7.5 L 10.5,2 M 9,7 L 9,10.5 L 2,10.5 L 2,3.5 L 5.5,3.5"
                fill="none" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" stroke-linejoin="round"/>
        </svg>
        """);

    public static readonly SvgDocument Refresh = SvgDocument.Parse("""
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 12 12" width="12" height="12">
          <path d="M 10.5,6.5 A 4.3,4.3 0 1 1 9.4,3.3 M 9.8,1.5 L 9.8,4 L 7.3,4"
                fill="none" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" stroke-linejoin="round"/>
        </svg>
        """);

    public static readonly SvgDocument Close = SvgDocument.Parse("""
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 12 12" width="12" height="12">
          <path d="M 2.5,2.5 L 9.5,9.5 M 9.5,2.5 L 2.5,9.5"
                fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round"/>
        </svg>
        """);

    public static readonly SvgDocument Check = SvgDocument.Parse("""
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 12 12" width="12" height="12">
          <path d="M 2,6.5 L 4.8,9.2 L 10,3"
                fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"/>
        </svg>
        """);
}
