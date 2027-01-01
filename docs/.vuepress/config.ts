import { defineUserConfig } from 'vuepress'
import { viteBundler } from '@vuepress/bundler-vite'
import { head, plugin, theme } from './configs'
import { path } from '@vuepress/utils'

export default defineUserConfig({
   lang: 'en-US',
   title: 'Husky.Net',
   description: 'Git hooks made easy with husky.net task runner',
   bundler: viteBundler({
      configureVite: (config, isServer) => {
         if (isServer) {
            // bundle @vuepress/* packages in the SSR build so the `@internal/*`
            // alias is resolved at build time (upstream vuepress/core#1572)
            config.ssr = {
               ...config.ssr,
               noExternal: [/^@vuepress\//],
            }
         }
         return config
      },
   }),
   theme,
   plugins: plugin,
   port: 3000,
   base: '/Husky.Net/',
   head: head,
   markdown: {
      importCode: {
        handleImportPath: (str) => str
           .replace(/^@/, path.resolve(__dirname, '../../'))
           .replace(/^@src/, path.resolve(__dirname, '../../src/'))
           .replace(/^@husky/, path.resolve(__dirname, '../../src/Husky'))
      },
    },
})