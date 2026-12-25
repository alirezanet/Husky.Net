import { defaultTheme } from '@vuepress/theme-default'
import { getEditLinkPattern } from '@vuepress/theme-helper/shared'
import { navbar } from './navbar'
import { sidebar } from './sidebar'

export const theme = defaultTheme({
   editLink: {
      text: 'Help us improve this page!',
      pattern: getEditLinkPattern({ repo: 'alirezanet/husky.net', branch: 'master', dir: '/docs' }),
   },
   contributors: false,
   socialLinks: [
      { icon: 'github', link: 'https://github.com/alirezanet/husky.net' },
   ],
   navbar,
   sidebar,
})