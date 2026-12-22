namespace AMLabSlicer.Core.Printers;
// Array packing and error translation only. Planner implementation is C++.
public static class NativePosePlanner
{
 public static double[] SegmentBounds(double[] from,double[] to){
  if(from.Length!=5||to.Length!=5)throw new ArgumentException("Expected XYZAB endpoints.");
  var result=new double[2];NativeKinematics.Check(NativeKinematics.amlab_segment_bounds(from,to,result));return result;
 }
 public static double[] Refine(double[] points,double[] limits,double firstLayer,double[] tolerances) =>
  RefineCore(points,limits,firstLayer,tolerances,false,out _);
 public static double[] Refine(double[] points,double[] limits,double firstLayer,double[] tolerances,out int[] sourceIndices) =>
  RefineCore(points,limits,firstLayer,tolerances,true,out sourceIndices);
 private static double[] RefineCore(double[] points,double[] limits,double firstLayer,double[] tolerances,bool includeSourceIndices,out int[] sourceIndices){
  if(points.Length%7!=0||points.Length/7<2||limits.Length!=10||tolerances.Length!=4)throw new ArgumentException("Invalid refinement buffer lengths.");
  int point,axis;
  void CheckStatus(int value){
   if(value==6){
    var detail=new double[30];
    try {
     if(NativeKinematics.amlab_refinement_failure(detail)==0 && detail[29]>0)
      throw new ArgumentException(FormattableString.Invariant(
       $"五轴路径在细分点 {point} 无法满足插补容差。段长 {detail[28]:G4} mm，A 从 {detail[17]:F3}° 到 {detail[23]:F3}°，B 从 {detail[18]:F3}° 到 {detail[24]:F3}°。位置误差上界 {detail[26]:G4} mm，方向误差上界 {detail[27]:G4}°。"));
    }catch(EntryPointNotFoundException){/* Older ABI v3 libraries do not export failure details. */}
   }
   if(value!=0)throw new ArgumentException($"五轴插补检查失败：状态 {value}，细分点 {point}，轴 {axis}。2=姿态限位；3=XYZ限位；5=反向法向；6=细分预算不足或姿态不连续；7=内存不足。");
  }
  // The native size query solves the entire path, including pole recovery.
  // Give the first solve room for one split per segment. Only status 4
  // (insufficient output capacity) warrants a second solve with exact sizing.
  const int maxRows=1_000_000;
  int rows=points.Length/7;
  if(rows>maxRows)throw new ArgumentException("五轴路径输入超过 100 万点。");
  int capacity=Math.Min(maxRows,rows*2);
  for(int attempt=0;attempt<2;attempt++){
   var result=new double[capacity*7];
   sourceIndices=includeSourceIndices ? new int[capacity] : [];
   int actual;
   int status=includeSourceIndices
    ? NativeKinematics.amlab_refine_indexed(points,rows,limits,firstLayer,tolerances,capacity,result,out actual,out point,out axis,sourceIndices)
    : NativeKinematics.amlab_refine(points,rows,limits,firstLayer,tolerances,capacity,result,out actual,out point,out axis);
   if(status==4 && actual>capacity && actual<=maxRows && attempt==0){capacity=actual;continue;}
   CheckStatus(status);
   if(actual<rows || actual>capacity || (attempt>0 && actual!=capacity))
    throw new InvalidOperationException("Native refinement size mismatch.");
   Array.Resize(ref result,actual*7);
   if(includeSourceIndices)Array.Resize(ref sourceIndices,actual);
   return result;
  }
  throw new InvalidOperationException("Native refinement capacity exhausted.");
 }
 public static double[] Plan(double[] points,double[] limits,double firstLayer){
  if(points.Length%7!=0||points.Length/7<2||limits.Length!=10)throw new ArgumentException("Invalid native path buffer lengths.");
  var result=new double[checked(points.Length/7*6)];
  var status=NativeKinematics.amlab_plan(points,points.Length/7,limits,firstLayer,result,out var point,out var axis);
  if(status==2)throw new ArgumentException($"第 {point} 点没有满足 A/B 限位的姿态解。");
  if(status==3)throw new ArgumentException($"五轴补偿后第 {point} 点超出 {"XYZ"[axis]} 行程。");
  if(status!=0)throw new ArgumentException($"原生五轴路径输入无效，点索引 {point}。");
  return result;
 }
 public static double[] Analyze(double[] poses,double[] deposit){
  if(deposit.Length<1||poses.Length!=checked(deposit.Length*6))throw new ArgumentException("Invalid diagnostic buffer lengths.");
  var result=new double[8];NativeKinematics.Check(NativeKinematics.amlab_analyze(poses,deposit,deposit.Length,result));return result;
 }
}
