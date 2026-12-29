import {basename} from "node:path"

export function locations(map:{sources:string[],mappings:string},entry:string){
  const alphabet="ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/"
  let file=0,row=0,column=0
  const table:Record<number,number[][]>={}
  const source=basename(entry)
  const selected=map.sources.map(name=>basename(name)===source)
  for(const [line,segments] of map.mappings.split(";").entries()){
    let generated=0
    for(const segment of segments.split(",")){
      const fields:number[]=[]
      let shift=0,acc=0
      for(const character of segment){
        const digit=alphabet.indexOf(character)
        if(digit<0)throw Error("Invalid compiler source map")
        acc+=(digit&31)<<shift
        if(digit&32)shift+=5
        else{
          fields.push(acc&1?-(acc>>>1):acc>>>1)
          shift=acc=0
        }
      }
      generated+=fields[0]??0
      if(fields.length<4)continue
      file+=fields[1]
      row+=fields[2]
      column+=fields[3]
      if(selected[file])(table[line+1]??=[]).push([generated+1,row+1,column+1])
    }
  }
  return JSON.stringify({source,table})
}
