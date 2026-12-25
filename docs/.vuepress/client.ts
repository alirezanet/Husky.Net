import { defineClientConfig } from '@vuepress/client'
import { version } from './configs'

export default defineClientConfig({
   enhance: ({ app }) => {
      app.config.globalProperties.$version = version
   },
})