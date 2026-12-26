<#macro content>
  <#if (client.name)?has_content>
    <p class="instance-destination">${msg("instanceDestination", client.name)}</p>
  </#if>
</#macro>
