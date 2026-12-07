/** @type {import('tailwindcss').Config} */
module.exports = {
  content: [
    './Components/**/*.razor',
    './Components/**/*.cs',
    './wwwroot/js/**/*.js'
  ],
  theme: {
    extend: {
      colors: {
        canvas: '#F8FAFD',
        surface: '#FFFFFF',
        container: '#EDF2FA',
        primary: '#1A73E8',
        primaryHover: '#1557B0',
        selected: '#E8F0FE',
        ink: '#1F1F1F',
        muted: '#5F6368',
        line: '#E0E3E7',
        success: '#1E8E3E',
        warn: '#F9AB00',
      },
      fontFamily: {
        sans: ['"Inter Variable"', 'Inter', 'system-ui', '-apple-system', 'sans-serif'],
      },
      boxShadow: {
        float: '0 1px 3px 0 rgba(0, 0, 0, 0.08)',
        modal: '0 8px 24px 0 rgba(0, 0, 0, 0.16)',
      },
      spacing: {
        '84': '21rem',
      },
    },
  },
  plugins: [],
}
